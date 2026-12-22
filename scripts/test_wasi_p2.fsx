#load "../user/boxes/WasmProgram.fs"
#load "../user/boxes/WasmMemory.fs"
#load "../os/vfs_scope.fs"
#load "../os/wasi_p2.fs"

open System
open System.Text
open WasiP2

// ============================================================================
// Minimal WebAssembly v1 (.wasm) Binary Assembler for Test Modules
// ============================================================================

let encUtf8 (s: string) : byte[] = Encoding.UTF8.GetBytes(s)
let decUtf8 (b: byte[]) : string = Encoding.UTF8.GetString(b)

let lebU32 (v: uint32) : byte[] =
    let out = ResizeArray<byte>()
    let mutable n = v
    let mutable go = true
    while go do
        let b = byte (n &&& 0x7Fu)
        n <- n >>> 7
        if n <> 0u then out.Add(b ||| 0x80uy)
        else
            out.Add(b)
            go <- false
    out.ToArray()

let lebI32 (v: int) : byte[] =
    let out = ResizeArray<byte>()
    let mutable n = v
    let mutable go = true
    while go do
        let b = n &&& 0x7F
        n <- n >>> 7
        let signBit = (b &&& 0x40) <> 0
        if (n = 0 && not signBit) || (n = -1 && signBit) then
            out.Add(byte b)
            go <- false
        else
            out.Add(byte (b ||| 0x80))
    out.ToArray()

let cat (parts: byte[] list) : byte[] =
    let total = parts |> List.sumBy (fun p -> p.Length)
    let out = Array.zeroCreate<byte> total
    let mutable off = 0
    for p in parts do
        Array.Copy(p, 0, out, off, p.Length)
        off <- off + p.Length
    out

let vec (items: byte[] list) : byte[] =
    cat (lebU32 (uint32 items.Length) :: items)

let sec (id: byte) (payload: byte[]) : byte[] =
    cat [ [| id |]; lebU32 (uint32 payload.Length); payload ]

let wasmName (s: string) : byte[] =
    let b = encUtf8 s
    cat [ lebU32 (uint32 b.Length); b ]

let i32t = 0x7Fuy
let i64t = 0x7Euy

let funcType (ps: byte list) (rs: byte list) : byte[] =
    cat [ [| 0x60uy |]; vec (ps |> List.map (fun b -> [| b |])); vec (rs |> List.map (fun b -> [| b |])) ]

let impFunc (modName: string) (fieldName: string) (typeIdx: int) : byte[] =
    cat [ wasmName modName; wasmName fieldName; [| 0x00uy |]; lebU32 (uint32 typeIdx) ]

let expFunc (name: string) (funcIdx: int) : byte[] =
    cat [ wasmName name; [| 0x00uy |]; lebU32 (uint32 funcIdx) ]

let memSec (minPages: int) (maxPages: int) : byte[] =
    sec 5uy (vec [ cat [ [| 0x01uy |]; lebU32 (uint32 minPages); lebU32 (uint32 maxPages) ] ])

let dataSeg (offset: int) (data: byte[]) : byte[] =
    cat [ [| 0x00uy; 0x41uy |]; lebI32 offset; [| 0x0Buy |]; lebU32 (uint32 data.Length); data ]

let codeBody (localGroups: (int * byte) list) (instrs: byte[]) : byte[] =
    let body =
        cat [
            vec (localGroups |> List.map (fun (cnt, ty) -> cat [ lebU32 (uint32 cnt); [| ty |] ]))
            instrs
            [| 0x0Buy |]
        ]
    cat [ lebU32 (uint32 body.Length); body ]

let buildWasm (types: byte[] list) (imports: byte[] list) (funcs: int list) (minP: int) (maxP: int) (exports: byte[] list) (codes: byte[] list) (datas: byte[] list) : byte[] =
    let parts = ResizeArray<byte[]>()
    parts.Add([| 0x00uy; 0x61uy; 0x73uy; 0x6Duy; 0x01uy; 0x00uy; 0x00uy; 0x00uy |])
    if not types.IsEmpty then parts.Add(sec 1uy (vec types))
    if not imports.IsEmpty then parts.Add(sec 2uy (vec imports))
    if not funcs.IsEmpty then parts.Add(sec 3uy (vec (funcs |> List.map (fun t -> lebU32 (uint32 t)))))
    if minP > 0 then parts.Add(memSec minP maxP)
    if not exports.IsEmpty then parts.Add(sec 7uy (vec exports))
    if not codes.IsEmpty then parts.Add(sec 10uy (vec codes))
    if not datas.IsEmpty then parts.Add(sec 11uy (vec datas))
    cat (Seq.toList parts)

let opI32Const (v: int) = cat [ [| 0x41uy |]; lebI32 v ]
let opCall (idx: int) = cat [ [| 0x10uy |]; lebU32 (uint32 idx) ]
let opLocalGet (idx: int) = cat [ [| 0x20uy |]; lebU32 (uint32 idx) ]
let opLocalSet (idx: int) = cat [ [| 0x21uy |]; lebU32 (uint32 idx) ]
let opLocalTee (idx: int) = cat [ [| 0x22uy |]; lebU32 (uint32 idx) ]
let opDrop = [| 0x1Auy |]
let opI32Add = [| 0x6Auy |]
let opI32Sub = [| 0x6Buy |]
let opI32Load (off: int) = cat [ [| 0x28uy; 0x02uy |]; lebU32 (uint32 off) ]
let opI32Store (off: int) = cat [ [| 0x36uy; 0x02uy |]; lebU32 (uint32 off) ]
let opI64Load (off: int) = cat [ [| 0x29uy; 0x03uy |]; lebU32 (uint32 off) ]
let opI32DivS = [| 0x6Duy |]
let opLoopVoid = [| 0x03uy; 0x40uy |]
let opBr (d: int) = cat [ [| 0x0Cuy |]; lebU32 (uint32 d) ]
let opEnd = [| 0x0Buy |]

// ============================================================================
// Test Harness
// ============================================================================

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

let makeTestClock () =
    let mutable mono = 1000000L
    let mutable wall = 1735689600000000000L
    createClockCap
        (fun () -> mono <- mono + 123456L; mono)
        1000L
        (fun () -> wall <- wall + 1000000L; wall)
        1000L

let bridgeVfsScope (grant: VfsScope.Grant) : FsCap =
    let mapErr e =
        match e with
        | VfsScope.Revoked -> Perm
        | VfsScope.InvalidPath -> Inval
        | VfsScope.Denied -> Access
        | VfsScope.QuotaExceeded | VfsScope.EntryLimitExceeded -> NoSpc
        | VfsScope.NotFound -> NoEnt
        | VfsScope.AlreadyExists -> Exist
        | VfsScope.IsDirectory -> IsDir
        | VfsScope.NotDirectory -> NotDir
        | VfsScope.NotEmpty -> NotEmpty
        | VfsScope.BackendError -> Io
    let mapKind k = match k with VfsScope.File -> FsFile | VfsScope.Dir -> FsDir
    { IsLive = fun () -> VfsScope.isLive grant
      Rights = fun () -> match VfsScope.grantRights grant with VfsScope.ReadOnly -> FsReadOnly | VfsScope.ReadWrite -> FsReadWrite
      ByteQuota = fun () -> VfsScope.grantByteQuota grant
      Stat = fun p -> match VfsScope.stat grant p with VfsScope.Ok s -> Ok { Kind = mapKind s.Kind; Size = s.Size } | VfsScope.Err e -> Err (mapErr e)
      List = fun p -> match VfsScope.list grant p with VfsScope.Ok xs -> Ok (xs |> Array.map (fun e -> { Name = e.Name; Kind = mapKind e.Kind; Size = e.Size })) | VfsScope.Err e -> Err (mapErr e)
      ReadFile = fun p -> match VfsScope.read grant p with VfsScope.Ok b -> Ok b | VfsScope.Err e -> Err (mapErr e)
      WriteFile = fun p d -> match VfsScope.write grant p d with VfsScope.Ok () -> Ok () | VfsScope.Err e -> Err (mapErr e)
      Delete = fun p -> match VfsScope.delete grant p with VfsScope.Ok () -> Ok () | VfsScope.Err e -> Err (mapErr e)
      Mkdir = fun p -> match VfsScope.mkdir grant p with VfsScope.Ok () -> Ok () | VfsScope.Err e -> Err (mapErr e)
      Revoke = fun () -> VfsScope.revoke grant }

// ============================================================================
// 1. Real Wasm Guest: wasi:cli/stdout + wasi:cli/stderr + Quota
// ============================================================================

let testCli () =
    let host = createHost { emptyCapabilities with Stdout = Some (createCaptureSink 16); Stderr = Some (createCaptureSink 8) }
    let wasm =
        buildWasm
            [ funcType [ i32t; i32t ] [ i32t ]; funcType [] [ i32t ] ]
            [ impFunc "wasi:cli/stdout" "write" 0; impFunc "wasi:cli/stderr" "write" 0 ]
            [ 1 ] 1 1
            [ expFunc "main" 2 ]
            [ codeBody [] (cat [
                opI32Const 0; opI32Const 11; opCall 0; opDrop
                opI32Const 16; opI32Const 4; opCall 1
              ]) ]
            [ dataSeg 0 (encUtf8 "hello-wasi!"); dataSeg 16 (encUtf8 "warn") ]
    match runModule host wasm "main" [||] 10000 1 with
    | Ok r ->
        check "cli-wasm-rc" (r.ReturnValue = 4L)
        check "cli-stdout-bytes" (decUtf8 (readStdout host) = "hello-wasi!")
        check "cli-stderr-bytes" (decUtf8 (readStderr host) = "warn")
    | Err e ->
        printfn "cli err: %A" e
        check "cli-wasm-run" false
    // Exceed stdout quota (remaining = 5 bytes)
    check "cli-stdout-quota" (match cliStdoutWrite host (encUtf8 "123456") with Err NoSpc -> true | _ -> false)

// ============================================================================
// 2. Real Wasm Guest: Clocks & RNG (Preview 2 + Preview 1)
// ============================================================================

let testClocksAndRng () =
    let host = createHost { emptyCapabilities with Clock = Some (makeTestClock ()); Rng = Some (deterministicRng 0xDEADBEEFCAFEBABEUL) }
    let wasm =
        buildWasm
            [ funcType [] [ i64t ]; funcType [ i32t; i32t ] [ i32t ]; funcType [] [ i64t ] ]
            [ impFunc "wasi:clocks/monotonic-clock" "now" 0
              impFunc "wasi:clocks/wall-clock" "now" 0
              impFunc "wasi:random/random" "get-random-u64" 0
              impFunc "wasi:random/random" "get-random-bytes" 1 ]
            [ 2 ] 1 1
            [ expFunc "probe" 4 ]
            [ codeBody [ (1, i64t) ] (cat [
                opCall 0; opDrop
                opCall 1; opDrop
                opCall 2; opDrop
                opI32Const 32; opI32Const 16; opCall 3; opDrop
                opCall 0
              ]) ]
            []
    match runModule host wasm "probe" [||] 10000 1 with
    | Ok r ->
        check "clock-mono-monotonic" (r.ReturnValue = 1246912L)
        let randSlice = Array.sub r.Memory 32 16
        check "rng-nonzero" (randSlice |> Array.exists (fun b -> b <> 0uy))
    | Err _ -> check "clocks-rng-wasm" false
    // Determinism check with identical seed
    let hA = createHost { emptyCapabilities with Rng = Some (deterministicRng 42UL) }
    let hB = createHost { emptyCapabilities with Rng = Some (deterministicRng 42UL) }
    check "rng-deterministic" (randomBytes hA 32 = randomBytes hB 32)
    check "rng-max-limit" (match randomBytes hA (maxRandomRequestBytes + 1) with Err Inval -> true | _ -> false)

// ============================================================================
// 3. Real Wasm Guest: wasi:filesystem/types (R/W, Traversal, Symlink, RO, Quota, Revoke)
// ============================================================================

let testFilesystem () =
    let fs =
        createMemFsCap FsReadWrite 64L 8
            [| ("doc.txt", FsFile, encUtf8 "alpha")
               ("sub", FsDir, [||])
               ("sub/nested.txt", FsFile, encUtf8 "beta")
               ("evil_link", FsSymlink, encUtf8 "/etc/shadow") |]
    let host = createHost { emptyCapabilities with Fs = Some fs }
    // Guest opens "doc.txt", reads into 256, opens "new.txt" write+create (flags=3), writes "gamma", closes both.
    let wasm =
        buildWasm
            [ funcType [] [ i64t ]
              funcType [ i64t; i32t; i32t; i32t ] [ i64t ]
              funcType [ i64t; i32t; i32t ] [ i32t ]
              funcType [ i64t ] [ i32t ]
              funcType [] [ i32t ] ]
            [ impFunc "wasi:filesystem/types" "preopen-dir" 0
              impFunc "wasi:filesystem/types" "open-at" 1
              impFunc "wasi:filesystem/types" "read" 2
              impFunc "wasi:filesystem/types" "write" 2
              impFunc "wasi:filesystem/types" "close" 3 ]
            [ 4 ] 1 1
            [ expFunc "fs_rw" 5 ]
            [ codeBody [ (3, i64t) ] (cat [
                // dirH = preopen-dir()
                opCall 0; opLocalSet 0
                // f1 = open-at(dirH, "doc.txt"@0 len=7, flags=0)
                opLocalGet 0; opI32Const 0; opI32Const 7; opI32Const 0; opCall 1; opLocalSet 1
                // n = read(f1, 256, 32)
                opLocalGet 1; opI32Const 256; opI32Const 32; opCall 2; opDrop
                // close(f1)
                opLocalGet 1; opCall 4; opDrop
                // f2 = open-at(dirH, "new.txt"@16 len=7, flags=3 (write|create))
                opLocalGet 0; opI32Const 16; opI32Const 7; opI32Const 3; opCall 1; opLocalSet 2
                // w = write(f2, "gamma"@32 len=5)
                opLocalGet 2; opI32Const 32; opI32Const 5; opCall 3
                // return w (leave handle open to verify close below)
              ]) ]
            [ dataSeg 0 (encUtf8 "doc.txt")
              dataSeg 16 (encUtf8 "new.txt")
              dataSeg 32 (encUtf8 "gamma") ]
    match runModule host wasm "fs_rw" [||] 20000 1 with
    | Ok r ->
        check "fs-wasm-write-rc" (r.ReturnValue = 5L)
        check "fs-wasm-read-doc" (decUtf8 (Array.sub r.Memory 256 5) = "alpha")
    | Err e ->
        printfn "fs err: %A" e
        check "fs-wasm-run" false

    let dirH = match fsPreopenDir host with Ok h -> h | Err _ -> failwith "preopen"
    // Verify written file persists
    match fsOpen host dirH "new.txt" false false false false with
    | Ok h ->
        check "fs-new-persisted" (match fsRead host h 32 with Ok b -> decUtf8 b = "gamma" | _ -> false)
        closeHandle host h |> ignore
    | Err _ -> check "fs-new-persisted" false

    // Strict containment & traversal rejections
    let badPaths = [
        "../secret"
        "sub/../../secret"
        "/etc/passwd"
        "sub\\secret"
        "sub//nested.txt"
        "sub/"
        "bad\000name"
        String.replicate 60 "a"
    ]
    for bp in badPaths do
        check ("fs-reject-" + bp.Replace("\000", "NUL").Substring(0, min 12 bp.Length))
              (match fsOpen host dirH bp false false false false with Err Inval -> true | _ -> false)

    // Dot normalization strictly inside subtree
    check "fs-dot-normalize" (match fsOpen host dirH "./sub/./nested.txt" false false false false with Ok h -> closeHandle host h |> ignore; true | _ -> false)

    // Symlink rejections (flag AND target node)
    check "fs-deny-follow-flag" (match fsOpen host dirH "doc.txt" false false false true with Err Loop -> true | _ -> false)
    check "fs-deny-symlink-node" (match fsOpen host dirH "evil_link" false false false false with Err Loop -> true | _ -> false)

    // Byte quota enforcement (used = 5+4+5 = 14, quota = 64 -> writing 60 bytes fails with NoSpc)
    match fsOpen host dirH "big.txt" true true false false with
    | Ok bh ->
        check "fs-quota-deny" (match fsWrite host bh (Array.zeroCreate<byte> 60) with Err NoSpc -> true | _ -> false)
        closeHandle host bh |> ignore
    | Err _ -> check "fs-quota-open" false

    // Read-only attenuation
    let roFs = createMemFsCap FsReadOnly 64L 4 [| ("ro.txt", FsFile, encUtf8 "immutable") |]
    let roHost = createHost { emptyCapabilities with Fs = Some roFs }
    let roDir = match fsPreopenDir roHost with Ok h -> h | Err _ -> failwith "ro preopen"
    check "fs-ro-read-ok" (match fsOpen roHost roDir "ro.txt" false false false false with Ok h -> closeHandle roHost h |> ignore; true | _ -> false)
    check "fs-ro-write-deny" (match fsOpen roHost roDir "ro.txt" true false false false with Err Rofs -> true | _ -> false)
    check "fs-ro-mkdir-deny" (match fsMkdir roHost roDir "dir" with Err Rofs -> true | _ -> false)
    check "fs-ro-unlink-deny" (match fsUnlink roHost roDir "ro.txt" with Err Rofs -> true | _ -> false)

    // Revocation check via Wasm guest after fsRevoke
    fsRevoke host
    check "fs-revoked-preopen" (match fsPreopenDir host with Err BadF -> true | _ -> false)
    check "fs-revoked-direct" (match fsStatAt host dirH "doc.txt" with Err Perm -> true | _ -> false)

// ============================================================================
// 4. Real VfsScope.Grant Bridge Test
// ============================================================================

let testVfsScopeBridge () =
    let files = System.Collections.Generic.Dictionary<string, byte[]>()
    let dirs = System.Collections.Generic.HashSet<string>()
    dirs.Add("") |> ignore
    dirs.Add("app") |> ignore
    dirs.Add("secret") |> ignore
    let key (segs: string[]) = String.Join("/", segs)
    files.[key [| "app"; "cfg.ini" |]] <- encUtf8 "ok=1"
    files.[key [| "secret"; "key.pem" |]] <- encUtf8 "TOPSECRET"
    let store : VfsScope.BackingStore = {
        Stat = fun segs ->
            let k = key segs
            if dirs.Contains k then VfsScope.Ok { Kind = VfsScope.Dir; Size = 0L }
            elif files.ContainsKey k then VfsScope.Ok { Kind = VfsScope.File; Size = int64 files.[k].Length }
            else VfsScope.Err VfsScope.NotFound
        List = fun segs ->
            let k = key segs
            if not (dirs.Contains k) then VfsScope.Err VfsScope.NotFound
            else VfsScope.Ok [||]
        ReadFile = fun segs ->
            let k = key segs
            if files.ContainsKey k then VfsScope.Ok (Array.copy files.[k])
            else VfsScope.Err VfsScope.NotFound
        WriteFile = fun segs data ->
            files.[key segs] <- Array.copy data
            VfsScope.Ok ()
        Delete = fun segs ->
            files.Remove(key segs) |> ignore
            VfsScope.Ok ()
        Mkdir = fun segs ->
            dirs.Add(key segs) |> ignore
            VfsScope.Ok ()
    }
    let provider = VfsScope.createProvider store
    let grant =
        match VfsScope.issueRootGrant provider 7L "app" VfsScope.ReadWrite 256L 8 with
        | VfsScope.Ok g -> g
        | VfsScope.Err e -> failwithf "grant failed: %A" e
    let host = createHost { emptyCapabilities with Fs = Some (bridgeVfsScope grant) }
    let dirH = match fsPreopenDir host with Ok h -> h | Err _ -> failwith "preopen"
    match fsOpen host dirH "cfg.ini" false false false false with
    | Ok h ->
        check "vfsscope-read-allowed" (match fsRead host h 32 with Ok b -> decUtf8 b = "ok=1" | _ -> false)
        closeHandle host h |> ignore
    | Err _ -> check "vfsscope-read-allowed" false
    check "vfsscope-escape-blocked" (match fsOpen host dirH "../secret/key.pem" false false false false with Err Inval -> true | _ -> false)
    VfsScope.revoke grant
    check "vfsscope-revoked-enforced" (match fsOpen host dirH "cfg.ini" false false false false with Err Perm -> true | _ -> false)

// ============================================================================
// 5. Real Wasm Guest: wasi:sockets/tcp Allowlist + Quotas + Revoke
// ============================================================================

let testSockets () =
    let net =
        createNetCap
            [| { Host = "api.rbt.local"; Port = 443 } |]
            1 16L 16L (createMockTcpOps true)
    let host = createHost { emptyCapabilities with Net = Some net }
    let wasm =
        buildWasm
            [ funcType [ i32t; i32t; i32t ] [ i64t ]
              funcType [ i64t; i32t; i32t ] [ i32t ]
              funcType [ i64t ] [ i32t ]
              funcType [] [ i32t ] ]
            [ impFunc "wasi:sockets/tcp" "connect" 0
              impFunc "wasi:sockets/tcp" "send" 1
              impFunc "wasi:sockets/tcp" "recv" 1
              impFunc "wasi:sockets/tcp" "close" 2 ]
            [ 3 ] 1 1
            [ expFunc "tcp_test" 4 ]
            [ codeBody [ (1, i64t) ] (cat [
                // connect("api.rbt.local"@0 len=13, port=443)
                opI32Const 0; opI32Const 13; opI32Const 443; opCall 0; opLocalSet 0
                // send(sh, "ping!"@32 len=5)
                opLocalGet 0; opI32Const 32; opI32Const 5; opCall 1; opDrop
                // recv(sh, 64, 16)
                opLocalGet 0; opI32Const 64; opI32Const 16; opCall 2; opDrop
                // close(sh)
                opLocalGet 0; opCall 3
              ]) ]
            [ dataSeg 0 (encUtf8 "api.rbt.local"); dataSeg 32 (encUtf8 "ping!") ]
    match runModule host wasm "tcp_test" [||] 10000 1 with
    | Ok r ->
        check "tcp-wasm-close-ok" (r.ReturnValue = 0L)
        check "tcp-wasm-echo" (decUtf8 (Array.sub r.Memory 64 5) = "ping!")
    | Err e ->
        printfn "tcp err: %A" e
        check "tcp-wasm-run" false

    check "tcp-deny-host" (match tcpConnect host "evil.example" 443 with Err ConnRefused -> true | _ -> false)
    check "tcp-deny-port" (match tcpConnect host "api.rbt.local" 22 with Err ConnRefused -> true | _ -> false)
    check "tcp-case-insensitive-allow" (
        match tcpConnect host "API.RBT.LOCAL" 443 with
        | Ok h ->
            check "tcp-conn-limit" (match tcpConnect host "api.rbt.local" 443 with Err NoSpc -> true | _ -> false)
            check "tcp-tx-quota" (match tcpSend host h (Array.zeroCreate<byte> 12) with Err NoSpc -> true | _ -> false)
            closeHandle host h |> ignore
            true
        | Err _ -> false)
    let sh2 = match tcpConnect host "api.rbt.local" 443 with Ok h -> h | Err _ -> failwith "reconnect"
    tcpRevoke host
    check "tcp-deny-after-revoke" (match tcpSend host sh2 (encUtf8 "x") with Err Perm -> true | _ -> false)

// ============================================================================
// 6. Stale Handle Use-After-Close Rejection (Slot Reuse!)
// ============================================================================

let testStaleHandles () =
    let fs = createMemFsCap FsReadWrite 1024L 8 [| ("a.txt", FsFile, encUtf8 "AAA"); ("b.txt", FsFile, encUtf8 "BBB") |]
    let host = createHost { emptyCapabilities with Fs = Some fs }
    let dirH = match fsPreopenDir host with Ok h -> h | Err _ -> failwith "preopen"
    let h1 = match fsOpen host dirH "a.txt" false false false false with Ok h -> h | Err _ -> failwith "open a"
    let packed = packHandle h1
    check "handle-pack-roundtrip" (unpackHandle packed = h1)
    check "handle-close-h1" (match closeHandle host h1 with Ok () -> true | _ -> false)
    let h2 = match fsOpen host dirH "b.txt" false false false false with Ok h -> h | Err _ -> failwith "open b"
    // Slot is reused, generation MUST differ!
    check "handle-slot-reused" (h1.Id = h2.Id)
    check "handle-gen-bumped" (h1.Generation <> h2.Generation)
    check "stale-read-rejected" (match fsRead host h1 4 with Err BadF -> true | _ -> false)
    check "stale-stat-rejected" (match fsStat host h1 with Err BadF -> true | _ -> false)
    check "stale-close-rejected" (match closeHandle host h1 with Err BadF -> true | _ -> false)
    check "fresh-h2-works" (match fsRead host h2 4 with Ok b -> decUtf8 b = "BBB" | _ -> false)

// ============================================================================
// 7. Real Wasm Guest: rbt:cap/fonts & rbt:cap/kv
// ============================================================================

let testCustomCaps () =
    let fonts =
        createMemFontsCap
            [| { Handle = 3; Family = "Liberation Sans"; Weight = 400; Italic = false; Data = [| 0x00uy; 0x01uy; 0x00uy; 0x00uy |] }
               { Handle = 4; Family = "Liberation Mono"; Weight = 400; Italic = false; Data = [| 0x4Fuy; 0x54uy; 0x54uy; 0x4Fuy |] }
               { Handle = 5; Family = "Liberation Mono"; Weight = 700; Italic = false; Data = [| 0x01uy; 0x02uy; 0x03uy; 0x04uy |] } |]
            (Some [| "Liberation Mono" |]) (Some 400) false
    let kv = createKvCap KvReadWrite 2 32L [| ("theme", encUtf8 "dark") |]
    let host = createHost { emptyCapabilities with Fonts = Some fonts; Kv = Some kv }
    let wasm =
        buildWasm
            [ funcType [ i32t; i32t ] [ i32t ]
              funcType [ i32t; i32t; i32t; i32t ] [ i32t ]
              funcType [] [ i32t ] ]
            [ impFunc "rbt:cap/fonts" "list" 0
              impFunc "rbt:cap/fonts" "match" 1
              impFunc "rbt:cap/kv" "get" 1
              impFunc "rbt:cap/kv" "set" 1 ]
            [ 2 ] 1 1
            [ expFunc "caps_probe" 4 ]
            [ codeBody [] (cat [
                // fonts.list(out=128, cap=64)
                opI32Const 128; opI32Const 64; opCall 0; opDrop
                // fonts.match("Liberation Mono"@0 len=15, out=192, cap=64)
                opI32Const 0; opI32Const 15; opI32Const 192; opI32Const 64; opCall 1; opDrop
                // kv.get("theme"@32 len=5, out=256, cap=16)
                opI32Const 32; opI32Const 5; opI32Const 256; opI32Const 16; opCall 2; opDrop
                // kv.set("lang"@40 len=4, "fs"@48 len=2)
                opI32Const 40; opI32Const 4; opI32Const 48; opI32Const 2; opCall 3
              ]) ]
            [ dataSeg 0 (encUtf8 "Liberation Mono")
              dataSeg 32 (encUtf8 "theme")
              dataSeg 40 (encUtf8 "lang")
              dataSeg 48 (encUtf8 "fs") ]
    match runModule host wasm "caps_probe" [||] 10000 1 with
    | Ok r ->
        check "custom-kv-set-rc" (r.ReturnValue = 0L)
        check "fonts-list-attenuated" (decUtf8 (Array.sub r.Memory 128 23) = "4|Liberation Mono|400|0")
        check "fonts-match-attenuated" (decUtf8 (Array.sub r.Memory 192 23) = "4|Liberation Mono|400|0")
        check "kv-get-value" (decUtf8 (Array.sub r.Memory 256 4) = "dark")
    | Err e ->
        printfn "custom err: %A" e
        check "custom-wasm-run" false

    check "fonts-read-filtered-denied" (match fontsRead host 3 with Err Access -> true | _ -> false)
    check "fonts-read-weight-denied" (match fontsRead host 5 with Err Access -> true | _ -> false)
    check "fonts-read-allowed" (match fontsRead host 4 with Ok b -> b.Length = 4 && b.[0] = 0x4Fuy | _ -> false)
    check "kv-key-limit" (match kvSet host "extra" (encUtf8 "1") with Err NoSpc -> true | _ -> false)
    check "kv-bad-key-reject" (match kvSet host "../x" (encUtf8 "1") with Err Inval -> true | _ -> false)

    // Read-only attenuation & parent revocation propagation
    let kvRo = kv.AttenuateReadOnly ()
    check "kv-ro-read-ok" (match kvRo.Get "lang" with Ok b -> decUtf8 b = "fs" | _ -> false)
    check "kv-ro-write-deny" (match kvRo.Set "lang" (encUtf8 "rs") with Err Rofs -> true | _ -> false)
    check "kv-ro-del-deny" (match kvRo.Delete "lang" with Err Rofs -> true | _ -> false)
    revokeAll host
    check "kv-parent-revoke-kills-ro" (match kvRo.Get "lang" with Err Perm -> true | _ -> false)

// ============================================================================
// 8. Real Wasm Guest: WASI Preview 1 (fd_write scatter, clock_time_get, random_get, proc_exit)
// ============================================================================

let testPreview1 () =
    let host =
        createHost {
            emptyCapabilities with
                Stdout = Some (createCaptureSink 64)
                Clock = Some (makeTestClock ())
                Rng = Some (deterministicRng 0x9999UL)
        }
    // iovec[0] = (ptr=64, len=3 "RBT"), iovec[1] = (ptr=67, len=3 "-P1")
    let iov = Array.zeroCreate<byte> 16
    BitConverter.GetBytes(64).CopyTo(iov, 0)
    BitConverter.GetBytes(3).CopyTo(iov, 4)
    BitConverter.GetBytes(67).CopyTo(iov, 8)
    BitConverter.GetBytes(3).CopyTo(iov, 12)
    let wasm =
        buildWasm
            [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ]
              funcType [ i32t; i64t; i32t ] [ i32t ]
              funcType [ i32t; i32t ] [ i32t ]
              funcType [ i32t ] []
              funcType [] [] ]
            [ impFunc "wasi_snapshot_preview1" "fd_write" 0
              impFunc "wasi_snapshot_preview1" "clock_time_get" 1
              impFunc "wasi_snapshot_preview1" "random_get" 2
              impFunc "wasi_snapshot_preview1" "proc_exit" 3 ]
            [ 4 ] 1 1
            [ expFunc "_start" 4 ]
            [ codeBody [] (cat [
                // fd_write(1, iov@0, 2, nwritten@128)
                opI32Const 1; opI32Const 0; opI32Const 2; opI32Const 128; opCall 0; opDrop
                // clock_time_get(1, 0, out@136)
                opI32Const 1; [| 0x42uy; 0x00uy |]; opI32Const 136; opCall 1; opDrop
                // random_get(out@160, 8)
                opI32Const 160; opI32Const 8; opCall 2; opDrop
                // proc_exit(7)
                opI32Const 7; opCall 3
              ]) ]
            [ dataSeg 0 iov; dataSeg 64 (encUtf8 "RBT-P1") ]
    match runModule host wasm "_start" [||] 10000 1 with
    | Ok r ->
        check "p1-exit-code" (r.ExitCode = Some 7)
        check "p1-fd-write-scatter" (decUtf8 (readStdout host) = "RBT-P1")
        check "p1-nwritten" (BitConverter.ToInt32(r.Memory, 128) = 6)
        check "p1-clock" (BitConverter.ToInt64(r.Memory, 136) = 1123456L)
        check "p1-random" (BitConverter.ToInt64(r.Memory, 160) <> 0L)
    | Err e ->
        printfn "p1 err: %A" e
        check "p1-wasm-run" false
    // Out-of-bounds memory slice returns EFAULT (21)
    let mem = Array.zeroCreate<byte> 64
    check "p1-oob-efault" (p1FdWrite host mem 64 1 60 1 0 = errnoToInt Fault)

// ============================================================================
// 9. Fail-Closed Security Invariants (Unknown Import, Fuel, OOB, Div0)
// ============================================================================

let testFailClosed () =
    let host = createHost emptyCapabilities
    // Unknown ambient import -> rejected before execution
    let badImp =
        buildWasm
            [ funcType [] [] ]
            [ impFunc "env" "system" 0 ]
            [ 0 ] 0 0
            [ expFunc "main" 1 ]
            [ codeBody [] [||] ]
            []
    check "fail-closed-unknown-import" (match runModule host badImp "main" [||] 1000 1 with Err NoSys -> true | _ -> false)

    // Infinite loop -> fuel exhaustion
    let infLoop =
        buildWasm
            [ funcType [] [] ] [] [ 0 ] 0 0
            [ expFunc "spin" 0 ]
            [ codeBody [] (cat [ opLoopVoid; opBr 0; opEnd ]) ]
            []
    check "fuel-exhaustion-stops-loop" (match runModule host infLoop "spin" [||] 200 1 with Err NoSpc -> true | _ -> false)

    // Linear-memory OOB load -> Fault
    let oob =
        buildWasm
            [ funcType [] [ i32t ] ] [] [ 0 ] 1 1
            [ expFunc "oob" 0 ]
            [ codeBody [] (cat [ opI32Const 65536; opI32Load 0 ]) ]
            []
    check "mem-oob-traps" (match runModule host oob "oob" [||] 1000 1 with Err Fault -> true | _ -> false)

    // Division by zero -> Inval
    let div0 =
        buildWasm
            [ funcType [] [ i32t ] ] [] [ 0 ] 0 0
            [ expFunc "div0" 0 ]
            [ codeBody [] (cat [ opI32Const 42; opI32Const 0; opI32DivS ]) ]
            []
    check "div0-traps" (match runModule host div0 "div0" [||] 1000 1 with Err Inval -> true | _ -> false)

// ============================================================================
// 10. Existing rbt-os WasmMemory.fs & WasmProgram.fs Adapters
// ============================================================================

let testRbtWasmAdapters () =
    let host = createHost { emptyCapabilities with Stdout = Some (createCaptureSink 16); Clock = Some (makeTestClock ()) }
    let mem = Array.zeroCreate<byte> 65536
    // WasmMemory reads u64 at [arg]: offset+0 = hi32 (op=2 stdout byte), offset+4 = lo32 ('Z'=90)
    BitConverter.GetBytes(2).CopyTo(mem, 0)  // hi32 = 2 (stdout)
    BitConverter.GetBytes(90).CopyTo(mem, 4) // lo32 = 'Z'
    let dispatch word =
        if isHostRevoked host then None
        else
            let op = int ((uint64 word) >>> 32)
            let payload = int (word &&& 0xFFFFFFFFL)
            match op with
            | 2 -> match cliStdoutWrite host [| byte payload |] with Ok n -> Some (int64 n) | Err _ -> None
            | _ -> None
    let res = WasmMemory.run mem dispatch 0L
    check "wasm-memory-adapter-ok" (res = Some 1L && decUtf8 (readStdout host) = "Z")
    revokeAll host
    check "wasm-memory-adapter-revoked-traps" (WasmMemory.run mem dispatch 0L = None)

    // WasmProgram.run adapter: header(0), i32.const(0), rbt.read, return(1)
    let fs2 = createMemFsCap FsReadOnly 64L 4 [| ("secret.bin", FsFile, [| 0x42uy |]) |]
    let host2 = createHost { emptyCapabilities with Fs = Some fs2 }
    let dir2 = match fsPreopenDir host2 with Ok h -> h | Err _ -> failwith "dir2"
    let fh2 = match fsOpen host2 dir2 "secret.bin" false false false false with Ok h -> h | Err _ -> failwith "fh2"
    let progBytes =
        match fsRead host2 fh2 64 with
        | Ok b -> b
        | Err _ -> [||]
    let readCap i =
        if isHostRevoked host2 || not (fs2.IsLive ()) || i < 0 || i >= progBytes.Length then None
        else Some progBytes.[i]
    let img = "000000000000004100000000000000010000010f"
    check "wasm-program-adapter-ok" (
        match WasmProgram.run 0 0 0 "" img readCap progBytes.Length with
        | Some r -> r.Value = 0x42
        | None -> false)
    fsRevoke host2
    check "wasm-program-adapter-revoked-traps" (WasmProgram.run 0 0 0 "" img readCap progBytes.Length = None)

// ============================================================================
// Component Model (Layer 0x0d) Binary Assembler Helpers
// ============================================================================

let compPreamble = [| 0x00uy; 0x61uy; 0x73uy; 0x6Duy; 0x0Duy; 0x00uy; 0x01uy; 0x00uy |]

let buildComponent (sections: (byte * byte[]) list) : byte[] =
    cat (compPreamble :: (sections |> List.map (fun (id, payload) -> sec id payload)))

let compName (isInterface: bool) (s: string) : byte[] =
    cat [ [| if isInterface then 0x01uy else 0x00uy |]; wasmName s ]

let compCustomSec (name: string) (payload: byte[]) : byte * byte[] =
    (0uy, cat [ wasmName name; payload ])

let compCoreModSec (wasm: byte[]) : byte * byte[] =
    (1uy, wasm)

let compNestedSec (comp: byte[]) : byte * byte[] =
    (4uy, comp)

let compTypeSec (entries: byte[] list) : byte * byte[] =
    (7uy, vec entries)

let compCanonLift (coreFuncIdx: int) (opts: byte[] list) (typeIdx: int) : byte[] =
    cat [ [| 0x00uy; 0x00uy |]; lebU32 (uint32 coreFuncIdx); vec opts; lebU32 (uint32 typeIdx) ]

let compCanonLower (funcIdx: int) (opts: byte[] list) : byte[] =
    cat [ [| 0x01uy; 0x00uy |]; lebU32 (uint32 funcIdx); vec opts ]

let compCanonSec (entries: byte[] list) : byte * byte[] =
    (8uy, vec entries)

let compImportFunc (isInterface: bool) (name: string) (typeIdx: int) : byte[] =
    cat [ compName isInterface name; [| 0x01uy |]; lebU32 (uint32 typeIdx) ]

let compImportSec (entries: byte[] list) : byte * byte[] =
    (10uy, vec entries)

let compExport (isInterface: bool) (name: string) (sort: byte) (idx: int) : byte[] =
    cat [ compName isInterface name; [| sort |]; lebU32 (uint32 idx); [| 0x00uy |] ]

let compExportSec (entries: byte[] list) : byte * byte[] =
    (11uy, vec entries)

// ============================================================================
// 11. Wave 1: Component-Model Binary Parser (Layer 0x0d)
// ============================================================================

let testComponentParser () =
    let host = createHost { emptyCapabilities with Stdout = Some (createCaptureSink 64); Clock = Some (makeTestClock ()) }
    let coreMod =
        buildWasm
            [ funcType [ i32t; i32t ] [ i32t ]; funcType [] [ i32t ] ]
            [ impFunc "wasi:cli/stdout" "write" 0 ]
            [ 1 ] 1 1
            [ expFunc "greet" 1 ]
            [ codeBody [] (cat [ opI32Const 0; opI32Const 4; opCall 0 ]) ]
            [ dataSeg 0 (encUtf8 "comp") ]

    let nestedComp =
        buildComponent [
            compCustomSec "nested-meta" (encUtf8 "v1")
            compTypeSec [ [| 0x7Fuy |] ] // bool
        ]

    // Type section: bool, string, func()->string, list<u32>, option<u8>, result<u32,string>, resource(rep=u32), own(6), borrow(6)
    let typeEntries = [
        [| 0x7Fuy |]
        [| 0x73uy |]
        cat [ [| 0x40uy; 0x00uy; 0x00uy; 0x73uy |] ]
        cat [ [| 0x70uy; 0x79uy |] ]
        cat [ [| 0x6Buy; 0x7Duy |] ]
        cat [ [| 0x6Auy; 0x01uy; 0x79uy; 0x01uy; 0x73uy |] ]
        cat [ [| 0x3Fuy; 0x79uy; 0x00uy |] ]
        cat [ [| 0x69uy; 0x06uy |] ]
        cat [ [| 0x68uy; 0x06uy |] ]
    ]

    let fullComp =
        buildComponent [
            compCustomSec "producers" (encUtf8 "rbt-test")
            compTypeSec typeEntries
            compImportSec [
                compImportFunc true "wasi:cli/stdout@0.2.0" 2
                compImportFunc true "wasi:io/poll@0.2.0" 2
            ]
            compCoreModSec coreMod
            compCanonSec [
                compCanonLift 0 [ [| 0x00uy |]; cat [ [| 0x03uy |]; lebU32 0u ]; cat [ [| 0x04uy |]; lebU32 1u ] ] 2
                compCanonLower 0 [ [| 0x00uy |]; cat [ [| 0x03uy |]; lebU32 0u ] ]
                cat [ [| 0x02uy |]; lebU32 6u ] // resource.new
                cat [ [| 0x03uy |]; lebU32 6u ] // resource.drop
                cat [ [| 0x04uy |]; lebU32 6u ] // resource.rep
            ]
            compExportSec [
                compExport false "run-app" 0x01uy 0
                compExport true "rbt:app/main@0.1.0" 0x05uy 0
            ]
            compNestedSec nestedComp
        ]

    check "comp-is-component" (isComponentBinary fullComp)
    check "comp-core-is-not-component" (not (isComponentBinary coreMod))
    match parseComponent fullComp with
    | Ok pc ->
        check "comp-core-count" (pc.CoreModules.Length = 1)
        check "comp-types-count" (pc.Types.Length = 10) // 9 outer + 1 nested
        check "comp-imports-count" (pc.Imports.Length = 2 && pc.Imports.[0].IsInterface)
        check "comp-exports-count" (pc.Exports.Length = 2 && pc.Exports.[1].IsInterface)
        check "comp-canons-count" (pc.Canons.Length = 5)
        check "comp-canon-lift" (match pc.Canons.[0].Kind with CanonLift (0, 2) -> pc.Canons.[0].Options.Length = 3 | _ -> false)
        check "comp-canon-lower" (match pc.Canons.[1].Kind with CanonLower 0 -> pc.Canons.[1].Options.Length = 2 | _ -> false)
        check "comp-nested-count" (pc.NestedCount = 1 && pc.MaxDepthSeen = 1)
        check "comp-custom-skipped" (pc.CustomSectionsSkipped = 2)
    | Err e ->
        printfn "comp parse err: %A" e
        check "comp-parse-ok" false

    match runComponent host fullComp 0 "greet" [||] 10000 1 with
    | Ok r ->
        check "comp-run-rc" (r.ReturnValue = 4L)
        check "comp-run-stdout" (decUtf8 (readStdout host) = "comp")
    | Err e ->
        printfn "comp run err: %A" e
        check "comp-run-ok" false

    // Fail-closed: malformed, truncated, bad LEB128, bad custom UTF-8, depth exceeded
    check "comp-reject-trunc-hdr" (match parseComponent (Array.sub compPreamble 0 5) with Err Inval -> true | _ -> false)
    check "comp-reject-core-hdr" (match parseComponent coreMod with Err Inval -> true | _ -> false)
    check "comp-reject-trunc-sec" (match parseComponent (cat [ compPreamble; [| 0x07uy; 0x10uy; 0x01uy |] ]) with Err Inval -> true | _ -> false)
    check "comp-reject-leb-6byte" (match parseComponent (cat [ compPreamble; [| 0x00uy; 0x80uy; 0x80uy; 0x80uy; 0x80uy; 0x80uy; 0x00uy |] ]) with Err Inval -> true | _ -> false)
    check "comp-reject-leb-u32-ovf" (match parseComponent (cat [ compPreamble; [| 0x00uy; 0x80uy; 0x80uy; 0x80uy; 0x80uy; 0x10uy |] ]) with Err Inval -> true | _ -> false)
    check "comp-reject-trunc-core" (match parseComponent (buildComponent [ compCoreModSec (Array.sub coreMod 0 12) ]) with Err Inval -> true | _ -> false)
    check "comp-reject-bad-custom-utf8" (match parseComponent (buildComponent [ (0uy, [| 0x02uy; 0xC0uy; 0xAFuy |]) ]) with Err Inval -> true | _ -> false)
    check "comp-reject-bad-canon-opt" (match parseComponent (buildComponent [ compCanonSec [ compCanonLower 0 [ [| 0x7Fuy |] ] ] ]) with Err Inval -> true | _ -> false)
    check "comp-reject-trailing-garbage" (match parseComponent (buildComponent [ (7uy, [| 0x01uy; 0x7Fuy; 0x00uy |]) ]) with Err Inval -> true | _ -> false)

    // Nesting depth exceeded (maxComponentDepth = 4 -> depth 4 must fail with Overflow)
    let mutable deep = buildComponent [ compTypeSec [ [| 0x7Fuy |] ] ]
    for _ = 1 to maxComponentDepth do
        deep <- buildComponent [ compNestedSec deep ]
    check "comp-reject-depth-exceeded" (match parseComponent deep with Err Overflow -> true | _ -> false)

    // Oversized custom section rejected
    let bigCustom = buildComponent [ compCustomSec "huge" (Array.zeroCreate<byte> (maxCustomSectionBytes + 1)) ]
    check "comp-reject-oversized-custom" (match parseComponent bigCustom with Err NoSpc -> true | _ -> false)

    // Fail-closed: ungranted component import & unknown import rejected BEFORE executing core module
    let hNoFs = createHost { emptyCapabilities with Stdout = Some (createCaptureSink 16) }
    let compUnkImp =
        buildComponent [
            compTypeSec [ [| 0x40uy; 0x00uy; 0x01uy; 0x00uy |] ]
            compImportSec [ compImportFunc true "evil:ambient/shell@1.0.0" 0 ]
            compCoreModSec coreMod
        ]
    check "comp-reject-unknown-import" (match runComponent hNoFs compUnkImp 0 "greet" [||] 10000 1 with Err NoSys -> true | _ -> false)
    check "comp-no-exec-on-unknown" (readStdout hNoFs = [||])

    let compUngrantedFs =
        buildComponent [
            compTypeSec [ [| 0x40uy; 0x00uy; 0x01uy; 0x00uy |] ]
            compImportSec [ compImportFunc true "wasi:filesystem/types@0.2.0" 0 ]
            compCoreModSec coreMod
        ]
    check "comp-reject-ungranted-import" (match runComponent hNoFs compUngrantedFs 0 "greet" [||] 10000 1 with Err NoSys -> true | _ -> false)
    check "comp-no-exec-on-ungranted" (readStdout hNoFs = [||])

    let coreWithNet =
        buildWasm
            [ funcType [ i32t; i32t ] [ i32t ]; funcType [ i32t; i32t; i32t ] [ i64t ]; funcType [] [ i32t ] ]
            [ impFunc "wasi:cli/stdout" "write" 0; impFunc "wasi:sockets/tcp" "connect" 1 ]
            [ 2 ] 1 1
            [ expFunc "run" 2 ]
            [ codeBody [] (cat [ opI32Const 0; opI32Const 4; opCall 0 ]) ]
            [ dataSeg 0 (encUtf8 "nope") ]
    let compUngrantedCore = buildComponent [ compCoreModSec coreWithNet ]
    check "comp-reject-ungranted-core-imp" (match runComponent hNoFs compUngrantedCore 0 "run" [||] 10000 1 with Err NoSys -> true | _ -> false)
    check "comp-no-exec-on-ungranted-core" (readStdout hNoFs = [||])

// ============================================================================
// 12. Wave 1: Canonical ABI Memory Adapter (cabi_realloc, retptr, UTF-8, list/option/result)
// ============================================================================

let testCanonicalAbi () =
    // Strict UTF-8 validation tests
    let validUtf8 = encUtf8 "Aé€中😀"
    check "utf8-valid-roundtrip" (
        match decodeUtf8Strict validUtf8 0 validUtf8.Length with
        | Ok s ->
            match encodeUtf8Strict s with
            | Ok b -> b = validUtf8
            | Err _ -> false
        | Err _ -> false)
    check "utf8-reject-overlong-2" (match validateUtf8 [| 0xC0uy; 0xAFuy |] 0 2 with Err Inval -> true | _ -> false)
    check "utf8-reject-overlong-3" (match validateUtf8 [| 0xE0uy; 0x80uy; 0xAFuy |] 0 3 with Err Inval -> true | _ -> false)
    check "utf8-reject-overlong-4" (match validateUtf8 [| 0xF0uy; 0x80uy; 0x80uy; 0xAFuy |] 0 4 with Err Inval -> true | _ -> false)
    check "utf8-reject-surrogate-hi" (match validateUtf8 [| 0xEDuy; 0xA0uy; 0x80uy |] 0 3 with Err Inval -> true | _ -> false)
    check "utf8-reject-surrogate-lo" (match validateUtf8 [| 0xEDuy; 0xBFuy; 0xBFuy |] 0 3 with Err Inval -> true | _ -> false)
    check "utf8-reject-gt-10ffff" (match validateUtf8 [| 0xF4uy; 0x90uy; 0x80uy; 0x80uy |] 0 4 with Err Inval -> true | _ -> false)
    check "utf8-reject-f5" (match validateUtf8 [| 0xF5uy; 0x80uy; 0x80uy; 0x80uy |] 0 4 with Err Inval -> true | _ -> false)
    check "utf8-reject-stray-cont" (match validateUtf8 [| 0x80uy |] 0 1 with Err Inval -> true | _ -> false)
    check "utf8-reject-trunc-2" (match validateUtf8 [| 0xC2uy |] 0 1 with Err Inval -> true | _ -> false)
    check "utf8-reject-trunc-3" (match validateUtf8 [| 0xE2uy; 0x82uy |] 0 2 with Err Inval -> true | _ -> false)
    check "utf8-reject-trunc-4" (match validateUtf8 [| 0xF0uy; 0x9Fuy; 0x98uy |] 0 3 with Err Inval -> true | _ -> false)
    check "utf8-encode-reject-lone-surr" (match encodeUtf8Strict (string (char 0xD800)) with Err Inval -> true | _ -> false)

    // Bounded bump allocator tests
    let mem = Array.zeroCreate<byte> 1024
    let bump = match createCabiBump 128 512 1024 with Ok b -> b | Err _ -> failwith "bump"
    check "bump-reject-oob-region" (match createCabiBump 900 200 1024 with Err Fault -> true | _ -> false)
    check "bump-reject-bad-align" (match cabiBumpRealloc bump mem 1024 0 0 3 8 with Err Inval -> true | _ -> false)
    check "bump-overflow-newsize" (match cabiBumpRealloc bump mem 1024 0 0 8 0x7FFFFFFF with Err NoSpc -> true | _ -> false)
    let p1 = match cabiBumpRealloc bump mem 1024 0 0 1 3 with Ok p -> p | Err _ -> -1
    check "bump-p1" (p1 = 128)
    mem.[p1] <- 0x41uy; mem.[p1 + 1] <- 0x42uy; mem.[p1 + 2] <- 0x43uy
    let p2 = match cabiBumpRealloc bump mem 1024 p1 3 8 10 with Ok p -> p | Err _ -> -1
    check "bump-aligned-realloc-copy" (p2 = 136 && mem.[p2] = 0x41uy && mem.[p2 + 1] = 0x42uy && mem.[p2 + 2] = 0x43uy)
    check "bump-oob-old" (match cabiBumpRealloc bump mem 1024 1020 16 4 16 with Err Fault -> true | _ -> false)

    // Real guest-exported cabi_realloc Wasm module
    let reallocWasm =
        let globalSec = sec 6uy (vec [ cat [ [| i32t; 0x01uy; 0x41uy |]; lebI32 256; [| 0x0Buy |] ] ])
        let parts = [
            [| 0x00uy; 0x61uy; 0x73uy; 0x6Duy; 0x01uy; 0x00uy; 0x00uy; 0x00uy |]
            sec 1uy (vec [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ])
            sec 3uy (vec [ lebU32 0u ])
            memSec 1 1
            globalSec
            sec 7uy (vec [ expFunc "cabi_realloc" 0 ])
            // aligned = (global[0] + (align - 1)) & ~(align - 1); global[0] = aligned + newSize; return aligned
            sec 10uy (vec [ codeBody [ (1, i32t) ] (cat [
                [| 0x23uy; 0x00uy |] // global.get 0
                opLocalGet 2; opI32Const 1; opI32Sub; opI32Add
                opLocalGet 2; opI32Const 1; opI32Sub; opI32Const -1; [| 0x73uy |] // xor -1 = not
                [| 0x71uy |] // and
                opLocalTee 4 // aligned
                opLocalGet 3; opI32Add // aligned + newSize
                [| 0x24uy; 0x00uy |] // global.set 0
                opLocalGet 4
            ]) ])
        ]
        cat parts

    let host = createHost emptyCapabilities
    let inst = match instantiateModule host reallocWasm 1 with Ok i -> i | Err e -> failwithf "inst: %A" e
    let gAlloc = cabiAllocOfInstance inst "cabi_realloc" 10000
    let gMem = instanceMemory inst
    let gLen = instanceMemorySize inst

    // Lower & lift list<string>, option<u32>, result<list<option<u32>>, string> through REAL guest cabi_realloc!
    let lsTy = CabiList CabiString
    let lsVal = CValList [| CValString "rbt"; CValString "wasi-p2"; CValString "€😀" |]
    check "cabi-guest-list-str-rt" (
        match cabiLower gAlloc gMem gLen lsTy lsVal 0, cabiLift gMem gLen lsTy 0 with
        | Ok (), Ok (CValList xs) -> xs = (match lsVal with CValList a -> a | _ -> [||])
        | _ -> false)

    let optTy = CabiOption CabiU32
    check "cabi-opt-none" (
        match cabiLower gAlloc gMem gLen optTy (CValOption None) 16, cabiLift gMem gLen optTy 16 with
        | Ok (), Ok (CValOption None) -> true
        | _ -> false)
    check "cabi-opt-some" (
        match cabiLower gAlloc gMem gLen optTy (CValOption (Some (CValU32 0xCAFEBABEu))) 24, cabiLift gMem gLen optTy 24 with
        | Ok (), Ok (CValOption (Some (CValU32 0xCAFEBABEu))) -> true
        | _ -> false)

    let nestedResTy = CabiResult (Some (CabiList (CabiOption CabiU32)), Some CabiString)
    let okNested = CValResultOk (Some (CValList [| CValOption (Some (CValU32 7u)); CValOption None; CValOption (Some (CValU32 99u)) |]))
    let errNested = CValResultErr (Some (CValString "denied"))
    check "cabi-res-ok-nested" (
        match cabiLower gAlloc gMem gLen nestedResTy okNested 32, cabiLift gMem gLen nestedResTy 32 with
        | Ok (), Ok v -> v = okNested
        | _ -> false)
    check "cabi-res-err-nested" (
        match cabiLower gAlloc gMem gLen nestedResTy errNested 48, cabiLift gMem gLen nestedResTy 48 with
        | Ok (), Ok v -> v = errNested
        | _ -> false)

    // retptr multi-value lowering & lifting
    let retFields = [| CabiBool; CabiU32; CabiU64; CabiString; CabiOption CabiU16; CabiResult (Some CabiU32, Some CabiU8) |]
    let retVals = [| CValBool true; CValU32 42u; CValU64 0x0102030405060708UL; CValString "retptr-ok"; CValOption (Some (CValU16 515)); CValResultOk (Some (CValU32 777u)) |]
    check "cabi-retptr-rt" (
        match cabiLowerRetPtr gAlloc gMem gLen retFields retVals 64, cabiLiftRetPtr gMem gLen retFields 64 with
        | Ok sz, Ok got -> sz > 0 && got = retVals
        | _ -> false)
    check "cabi-retptr-unaligned" (match cabiLiftRetPtr gMem gLen retFields 65 with Err Inval -> true | _ -> false)
    check "cabi-retptr-oob" (match cabiLiftRetPtr gMem gLen retFields (gLen - 8) with Err Fault -> true | _ -> false)

    // Bad discriminants, unaligned list ptr, OOB string/list traps, overflow count wrap
    gMem.[128] <- 2uy
    check "cabi-bad-option-disc" (match cabiLift gMem gLen (CabiOption CabiU32) 128 with Err Inval -> true | _ -> false)
    check "cabi-bad-result-disc" (match cabiLift gMem gLen (CabiResult (Some CabiU32, None)) 128 with Err Inval -> true | _ -> false)
    check "cabi-bad-bool-disc" (match cabiLift gMem gLen CabiBool 128 with Err Inval -> true | _ -> false)
    // Invalid UTF-8 inside guest linear memory rejected by cabiLiftString
    gMem.[200] <- 0xEDuy; gMem.[201] <- 0xA0uy; gMem.[202] <- 0x80uy
    BitConverter.GetBytes(200u).CopyTo(gMem, 140)
    BitConverter.GetBytes(3u).CopyTo(gMem, 144)
    check "cabi-lift-str-reject-surrogate" (match cabiLiftString gMem gLen 140 with Err Inval -> true | _ -> false)
    // u32 wrap OOB string (ptr=0xFFFFFFF0, len=32)
    BitConverter.GetBytes(0xFFFFFFF0u).CopyTo(gMem, 140)
    BitConverter.GetBytes(32u).CopyTo(gMem, 144)
    check "cabi-lift-str-wrap-oob" (match cabiLiftString gMem gLen 140 with Err Fault -> true | _ -> false)
    // Unaligned list<u32> ptr
    BitConverter.GetBytes(201u).CopyTo(gMem, 148)
    BitConverter.GetBytes(2u).CopyTo(gMem, 152)
    check "cabi-lift-list-unaligned" (match cabiLiftList gMem gLen CabiU32 148 with Err Inval -> true | _ -> false)
    // Oversized list count
    BitConverter.GetBytes(200u).CopyTo(gMem, 148)
    BitConverter.GetBytes(0x20000000u).CopyTo(gMem, 152)
    check "cabi-lift-list-overflow-cnt" (match cabiLiftList gMem gLen CabiU64 148 with Err NoSpc -> true | _ -> false)

// ============================================================================
// 13. Wave 1: wasi:io/poll & wasi:io/streams + Monotonic Timer Poll + Revoke
// ============================================================================

let testIoPollAndStreams () =
    let mutable nowNs = 1000L
    let clk = createClockCap (fun () -> nowNs) 100L (fun () -> 1700000000000000000L + nowNs) 100L
    let host = createHost { emptyCapabilities with Stdout = Some (createCaptureSink 16); Clock = Some clk }

    // Ring pipe non-blocking transitions + backpressure + wrap-around
    let struct (pin, pout) = createRingPipe 8
    let ih = match ioCreateInputStream host pin with Ok h -> h | Err _ -> failwith "in"
    let oh = match ioCreateOutputStream host pout with Ok h -> h | Err _ -> failwith "out"
    let ip = match ioSubscribeStream host ih with Ok h -> h | Err _ -> failwith "ip"
    let op = match ioSubscribeStream host oh with Ok h -> h | Err _ -> failwith "op"

    check "io-empty-read-nonblock" (match ioInputStreamRead host ih 8 with Ok b -> b.Length = 0 | _ -> false)
    check "io-poll-in-not-ready-out-ready" (match ioPoll host [| ip; op |] with Ok r -> r = [| 1 |] | _ -> false)
    check "io-write-fill" (match ioOutputStreamWrite host oh (encUtf8 "12345678") with Ok 8 -> true | _ -> false)
    check "io-check-write-full" (match ioOutputStreamCheckWrite host oh with Ok 0 -> true | _ -> false)
    check "io-write-full-reject" (match ioOutputStreamWrite host oh (encUtf8 "x") with Err NoSpc -> true | _ -> false)
    check "io-poll-in-ready-out-full" (match ioPoll host [| ip; op |] with Ok r -> r = [| 0 |] | _ -> false)
    check "io-skip-read-wrap" (
        match ioInputStreamSkip host ih 4, ioOutputStreamWrite host oh (encUtf8 "ABCD"), ioInputStreamRead host ih 8 with
        | Ok 4, Ok 4, Ok b -> decUtf8 b = "5678ABCD"
        | _ -> false)

    // Monotonic timer pollable backed by ClockCap (overflow-free, zero rdtsc)
    let tp = match ioClockSubscribeDuration host 500L with Ok h -> h | Err _ -> failwith "tp"
    let tpMax = match ioClockSubscribeDuration host 0x7FFFFFFFFFFFFFFFL with Ok h -> h | Err _ -> failwith "tpMax"
    check "io-timer-reject-neg" (match ioClockSubscribeDuration host -1L with Err Inval -> true | _ -> false)
    check "io-timer-not-ready" (match ioPoll host [| tp; tpMax |] with Ok r -> r.Length = 0 | _ -> false)
    nowNs <- 1500L
    check "io-timer-ready" (match ioPoll host [| tp; tpMax |] with Ok r -> r = [| 0 |] | _ -> false)

    // Bounded poll list validation
    check "io-poll-empty-reject" (match ioPoll host [||] with Err Inval -> true | _ -> false)
    let tooMany = Array.create (maxPollables + 1) tp
    check "io-poll-oversized-reject" (match ioPoll host tooMany with Err Inval -> true | _ -> false)

    // Missing ClockCap -> Err NoSys
    let hNoClk = createHost emptyCapabilities
    check "io-timer-no-clock" (match ioClockSubscribeDuration hNoClk 10L with Err NoSys -> true | _ -> false)

    // Closing underlying stream invalidates derived pollable + stale handle rejection
    check "io-close-in" (match closeHandle host ih with Ok () -> true | _ -> false)
    check "io-stale-in-read" (match ioInputStreamRead host ih 4 with Err BadF -> true | _ -> false)
    check "io-poll-dead-stream" (match ioPoll host [| ip |] with Err BadF -> true | _ -> false)

    // Real Wasm guest using wasi:cli/stdout.get-stdout + wasi:io/streams + wasi:io/poll + subscribe-duration
    let wasmIo =
        buildWasm
            [ funcType [] [ i64t ]
              funcType [ i64t; i32t; i32t ] [ i32t ]
              funcType [ i64t ] [ i64t ]
              funcType [ i64t ] [ i32t ]
              funcType [] [ i32t ] ]
            [ impFunc "wasi:cli/stdout" "get-stdout" 0
              impFunc "wasi:io/streams" "write" 1
              impFunc "wasi:clocks/monotonic-clock" "subscribe-duration" 2
              impFunc "wasi:io/poll" "poll-ready" 3
              impFunc "wasi:io/streams" "drop-output-stream" 3
              impFunc "wasi:io/poll" "drop-pollable" 3 ]
            [ 4 ] 1 1
            [ expFunc "io_run" 6 ]
            [ codeBody [ (2, i64t) ] (cat [
                opCall 0; opLocalSet 0
                opLocalGet 0; opI32Const 0; opI32Const 6; opCall 1; opDrop
                [| 0x42uy; 0x00uy |]; opCall 2; opLocalSet 1 // subscribe-duration(0)
                opLocalGet 1; opCall 3 // poll-ready(timer) -> 1
                opLocalGet 0; opCall 4; opDrop
                opLocalGet 1; opCall 5; opDrop
              ]) ]
            [ dataSeg 0 (encUtf8 "stream") ]
    match runModule host wasmIo "io_run" [||] 10000 1 with
    | Ok r ->
        check "io-wasm-poll-ready" (r.ReturnValue = 1L)
        check "io-wasm-stdout" (decUtf8 (readStdout host) = "stream")
    | Err e ->
        printfn "io wasm err: %A" e
        check "io-wasm-run" false

    // Cascading revokeAll kills all remaining streams & pollables
    revokeAll host
    check "io-revoked-poll" (match ioPoll host [| op |] with Err Perm -> true | _ -> false)
    check "io-revoked-write" (match ioOutputStreamWrite host oh (encUtf8 "x") with Err Perm -> true | _ -> false)
    check "io-revoked-timer" (match ioClockSubscribeDuration host 0L with Err Perm -> true | _ -> false)

// ============================================================================
// 14. Wave 2: Component Sections 2/3/5/6/9 & Multi-Module Linking
// ============================================================================

let compCoreInstInstantiate (modIdx: int) (args: (string * int) list) : byte[] =
    cat [ [| 0x00uy |]; lebU32 (uint32 modIdx); vec (args |> List.map (fun (n, i) -> cat [ wasmName n; [| 0x12uy |]; lebU32 (uint32 i) ])) ]

let compCoreInstFromExports (exps: (string * byte * int) list) : byte[] =
    cat [ [| 0x01uy |]; vec (exps |> List.map (fun (n, cs, i) -> cat [ wasmName n; [| cs |]; lebU32 (uint32 i) ])) ]

let compCoreInstSec (entries: byte[] list) : byte * byte[] =
    (2uy, vec entries)

let compCoreTypeFunc (ps: byte list) (rs: byte list) : byte[] =
    cat [ [| 0x60uy |]; vec (ps |> List.map (fun b -> [| b |])); vec (rs |> List.map (fun b -> [| b |])) ]

let compCoreTypeMod (decls: byte[] list) : byte[] =
    cat [ [| 0x50uy |]; vec decls ]

let compCoreTypeSec (entries: byte[] list) : byte * byte[] =
    (3uy, vec entries)

let compInstInstantiate (compIdx: int) (args: (string * byte * byte option * int) list) : byte[] =
    let encArg (n, s, csOpt, idx) =
        let sBytes = match csOpt with Some cs -> [| s; cs |] | None -> [| s |]
        cat [ wasmName n; sBytes; lebU32 (uint32 idx) ]
    cat [ [| 0x00uy |]; lebU32 (uint32 compIdx); vec (args |> List.map encArg) ]

let compInstFromExports (exps: (bool * string * byte * byte option * int) list) : byte[] =
    let encExp (isIf, n, s, csOpt, idx) =
        let sBytes = match csOpt with Some cs -> [| s; cs |] | None -> [| s |]
        cat [ compName isIf n; sBytes; lebU32 (uint32 idx) ]
    cat [ [| 0x01uy |]; vec (exps |> List.map encExp) ]

let compInstSec (entries: byte[] list) : byte * byte[] =
    (5uy, vec entries)

let compAliasExport (sort: byte) (instIdx: int) (name: string) : byte[] =
    cat [ [| sort; 0x00uy |]; lebU32 (uint32 instIdx); wasmName name ]

let compAliasCoreExport (coreSort: byte) (coreInstIdx: int) (name: string) : byte[] =
    cat [ [| 0x00uy; coreSort; 0x01uy |]; lebU32 (uint32 coreInstIdx); wasmName name ]

let compAliasOuter (sort: byte) (coreSortOpt: byte option) (outerCt: int) (idx: int) : byte[] =
    let sBytes = match coreSortOpt with Some cs -> [| sort; cs |] | None -> [| sort |]
    cat [ sBytes; [| 0x02uy |]; lebU32 (uint32 outerCt); lebU32 (uint32 idx) ]

let compAliasSec (entries: byte[] list) : byte * byte[] =
    (6uy, vec entries)

let compStartSec (funcIdx: int) (argValIdxs: int list) (resCnt: int) : byte * byte[] =
    (9uy, cat [ lebU32 (uint32 funcIdx); vec (argValIdxs |> List.map (fun v -> lebU32 (uint32 v))); lebU32 (uint32 resCnt) ])

let compImportInst (isIf: bool) (name: string) (typeIdx: int) : byte[] =
    cat [ compName isIf name; [| 0x05uy |]; lebU32 (uint32 typeIdx) ]

let expMem (name: string) (memIdx: int) : byte[] =
    cat [ wasmName name; [| 0x02uy |]; lebU32 (uint32 memIdx) ]

let testMultiModuleComponentLinking () =
    // Build helper core module 0:
    //   imports: wasi:cli/stdout::write(i32, i32) -> i32
    //   global[0]: mut i32 = 0 (set to 1 by start hook `init`)
    //   memory 1..1: "hi!" at 0
    //   exports: "memory", "init"() -> (), "compute"(i32) -> i32 (x * 2 + global[0]), "bump"() -> i32
    let helperCore =
        let parts = [
            [| 0x00uy; 0x61uy; 0x73uy; 0x6Duy; 0x01uy; 0x00uy; 0x00uy; 0x00uy |]
            sec 1uy (vec [
                funcType [ i32t; i32t ] [ i32t ]
                funcType [] []
                funcType [ i32t ] [ i32t ]
                funcType [] [ i32t ]
            ])
            sec 2uy (vec [ impFunc "wasi:cli/stdout" "write" 0 ])
            sec 3uy (vec [ lebU32 1u; lebU32 2u; lebU32 3u ])
            memSec 1 1
            sec 6uy (vec [ cat [ [| i32t; 0x01uy; 0x41uy |]; lebI32 0; [| 0x0Buy |] ] ])
            sec 7uy (vec [ expMem "memory" 0; expFunc "init" 1; expFunc "compute" 2; expFunc "bump" 3 ])
            sec 10uy (vec [
                // init: global[0] = 1; write(0, 3); drop
                codeBody [] (cat [ opI32Const 1; [| 0x24uy; 0x00uy |]; opI32Const 0; opI32Const 3; opCall 0; opDrop ])
                // compute(x): x * 2 + global[0]
                codeBody [] (cat [ opLocalGet 0; opI32Const 2; [| 0x6Cuy |]; [| 0x23uy; 0x00uy |]; opI32Add ])
                // bump(): global[0] = global[0] + 1; return global[0]
                codeBody [] (cat [ [| 0x23uy; 0x00uy |]; opI32Const 1; opI32Add; [| 0x24uy; 0x00uy |]; [| 0x23uy; 0x00uy |] ])
            ])
            sec 11uy (vec [ dataSeg 0 (encUtf8 "hi!") ])
        ]
        cat parts

    // Build main core module 1:
    //   imports: helper::compute(i32) -> i32
    //   exports: "calc"(i32) -> i32 (helper::compute(x) + 10)
    let mainCore =
        buildWasm
            [ funcType [ i32t ] [ i32t ] ]
            [ impFunc "helper" "compute" 0 ]
            [ 0 ] 0 0
            [ expFunc "calc" 1 ]
            [ codeBody [] (cat [ opLocalGet 0; opCall 0; opI32Const 10; opI32Add ]) ]
            []

    let nestedWithStart =
        buildComponent [
            compTypeSec [ [| 0x40uy; 0x00uy; 0x01uy; 0x00uy |] ]
            compCoreModSec (buildWasm [ funcType [] [] ] [] [ 0 ] 0 0 [ expFunc "s" 0 ] [ codeBody [] [||] ] [])
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [ compAliasCoreExport 0x00uy 0 "s" ]
            compCanonSec [ compCanonLift 0 [] 0 ]
            compStartSec 0 [] 0
        ]

    // Full multi-module component using sections 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11!
    let multiComp =
        buildComponent [
            // core:type 0 = func(i32,i32)->i32; core:type 1 = module[import "wasi:cli/stdout" "write" func 0; export "compute" func 0]
            compCoreTypeSec [
                compCoreTypeFunc [ i32t; i32t ] [ i32t ]
                compCoreTypeMod [
                    cat [ [| 0x00uy |]; wasmName "wasi:cli/stdout"; wasmName "write"; [| 0x00uy; 0x00uy |] ]
                    cat [ [| 0x03uy |]; wasmName "compute"; [| 0x00uy; 0x00uy |] ]
                ]
            ]
            // type 0 = func()->(), type 1 = func(i32)->i32, type 2 = func(i32,i32)->i32
            compTypeSec [
                [| 0x40uy; 0x00uy; 0x01uy; 0x00uy |]
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x7Auy; 0x00uy; 0x7Auy |] ]
                cat [ [| 0x40uy; 0x02uy |]; wasmName "p"; [| 0x7Auy |]; wasmName "l"; [| 0x7Auy; 0x00uy; 0x7Auy |] ]
            ]
            // import component instance 0 = "wasi:cli/stdout@0.2.0"
            compImportSec [ compImportInst true "wasi:cli/stdout@0.2.0" 0 ]
            // alias export 0 "write" -> compFunc[0]
            compAliasSec [ compAliasExport 0x01uy 0 "write" ]
            // canon lower compFunc[0] -> coreFunc[0]
            compCanonSec [ compCanonLower 0 [] ]
            // core:instance 0 = from-exports { "write": coreFunc[0] }
            compCoreInstSec [ compCoreInstFromExports [ ("write", 0x00uy, 0) ] ]
            // core:module 0 = helperCore
            compCoreModSec helperCore
            // core:instance 1 = instantiate mod 0 { "wasi:cli/stdout": coreInst[0] }
            compCoreInstSec [ compCoreInstInstantiate 0 [ ("wasi:cli/stdout", 0) ] ]
            // alias core:export coreInst[1] "compute" -> coreFunc[1], "init" -> coreFunc[2], "memory" -> coreMem[0]
            compAliasSec [
                compAliasCoreExport 0x00uy 1 "compute"
                compAliasCoreExport 0x00uy 1 "init"
                compAliasCoreExport 0x02uy 1 "memory"
            ]
            // canon lift coreFunc[2] [] type 0 -> compFunc[1] (init)
            // canon lift coreFunc[1] [memory 0] type 1 -> compFunc[2] (compute)
            // canon lower compFunc[2] [] -> coreFunc[3] (bridge across canon lift/lower!)
            compCanonSec [
                compCanonLift 2 [] 0
                compCanonLift 1 [ cat [ [| 0x03uy |]; lebU32 0u ] ] 1
                compCanonLower 2 []
            ]
            // start section runs compFunc[1] (helper.init) automatically during instantiation!
            compStartSec 1 [] 0
            // core:instance 2 = from-exports { "compute": coreFunc[3] }
            compCoreInstSec [ compCoreInstFromExports [ ("compute", 0x00uy, 3) ] ]
            // core:module 1 = mainCore
            compCoreModSec mainCore
            // core:instance 3 = instantiate mod 1 { "helper": coreInst[2] }
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("helper", 2) ] ]
            // alias core:export coreInst[3] "calc" -> coreFunc[4]
            compAliasSec [ compAliasCoreExport 0x00uy 3 "calc" ]
            // canon lift coreFunc[4] [] type 1 -> compFunc[3]
            compCanonSec [ compCanonLift 4 [] 1 ]
            // instance 1 = from-exports { "calc": compFunc[3] }
            compInstSec [ compInstFromExports [ (false, "calc", 0x01uy, None, 3) ] ]
            // export "calc" func compFunc[3], export "rbt:app/math@0.1.0" instance compInst[1]
            compExportSec [
                compExport false "calc" 0x01uy 3
                compExport true "rbt:app/math@0.1.0" 0x05uy 1
            ]
            // nested component with its own single start section (must be allowed!)
            compNestedSec nestedWithStart
        ]

    match parseComponent multiComp with
    | Ok pc ->
        check "mm-parse-core-mods" (pc.CoreModules.Length = 3) // 2 root + 1 nested
        check "mm-parse-core-insts" (pc.CoreInstances.Length = 5) // 4 root + 1 nested
        check "mm-parse-core-types" (pc.CoreTypes.Length = 2)
        check "mm-parse-insts" (pc.Instances.Length = 1)
        check "mm-parse-aliases" (pc.Aliases.Length = 6) // 5 root + 1 nested
        check "mm-parse-start" (pc.Start.IsSome && pc.Start.Value.FuncIdx = 1)
        check "mm-parse-nested" (pc.NestedCount = 1)
    | Err e ->
        printfn "mm parse err: %A" e
        check "mm-parse-ok" false

    let host = createHost { emptyCapabilities with Stdout = Some (createCaptureSink 64) }
    match instantiateComponent host multiComp 10000 1 with
    | Err e ->
        printfn "mm inst err: %A" e
        check "mm-inst-ok" false
    | Ok lc ->
        check "mm-start-executed" (componentStartExecuted lc)
        check "mm-wasm-inst-count" (componentWasmInstanceCount lc = 2)
        check "mm-start-stdout" (decUtf8 (readStdout host) = "hi!")
        check "mm-export-calc" (match callComponentExport lc "calc" [| 21L |] 10000 with Ok r -> r.ReturnValue = 53L | _ -> false)
        check "mm-inst-export-calc" (match callComponentInstanceExport lc "rbt:app/math@0.1.0" "calc" [| 5L |] 10000 with Ok r -> r.ReturnValue = 21L | _ -> false)

    // runComponent automatically dispatches through multi-module linker
    let host2 = createHost { emptyCapabilities with Stdout = Some (createCaptureSink 64) }
    check "mm-run-component" (
        match runComponent host2 multiComp 0 "calc" [| 7L |] 10000 1 with
        | Ok r -> r.ReturnValue = 25L && decUtf8 (readStdout host2) = "hi!"
        | Err _ -> false)

    // Shared-nothing multi-instantiation of the same core module (independent globals!)
    let dualComp =
        buildComponent [
            compTypeSec [ [| 0x40uy; 0x00uy; 0x01uy; 0x00uy |]; cat [ [| 0x40uy; 0x00uy; 0x00uy; 0x7Auy |] ] ]
            compImportSec [ compImportInst true "wasi:cli/stdout@0.2.0" 0 ]
            compAliasSec [ compAliasExport 0x01uy 0 "write" ]
            compCanonSec [ compCanonLower 0 [] ]
            compCoreInstSec [ compCoreInstFromExports [ ("write", 0x00uy, 0) ] ]
            compCoreModSec helperCore
            // Instantiate helperCore TWICE
            compCoreInstSec [
                compCoreInstInstantiate 0 [ ("wasi:cli/stdout", 0) ]
                compCoreInstInstantiate 0 [ ("wasi:cli/stdout", 0) ]
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 1 "bump"
                compAliasCoreExport 0x00uy 2 "bump"
            ]
            compCanonSec [ compCanonLift 1 [] 1; compCanonLift 2 [] 1 ]
            compExportSec [
                compExport false "bump-a" 0x01uy 1
                compExport false "bump-b" 0x01uy 2
            ]
        ]
    let hostDual = createHost { emptyCapabilities with Stdout = Some (createCaptureSink 64) }
    match instantiateComponent hostDual dualComp 10000 1 with
    | Ok lc ->
        let a1 = match callComponentExport lc "bump-a" [||] 10000 with Ok r -> r.ReturnValue | _ -> -1L
        let a2 = match callComponentExport lc "bump-a" [||] 10000 with Ok r -> r.ReturnValue | _ -> -1L
        let b1 = match callComponentExport lc "bump-b" [||] 10000 with Ok r -> r.ReturnValue | _ -> -1L
        check "mm-shared-nothing-globals" (a1 = 1L && a2 = 2L && b1 = 1L)
    | Err e ->
        printfn "dual err: %A" e
        check "mm-dual-ok" false

    // CanonLift with post-return option
    let prCore =
        cat [
            [| 0x00uy; 0x61uy; 0x73uy; 0x6Duy; 0x01uy; 0x00uy; 0x00uy; 0x00uy |]
            sec 1uy (vec [ funcType [] [ i32t ]; funcType [ i32t ] [] ])
            sec 3uy (vec [ lebU32 0u; lebU32 1u; lebU32 0u ])
            sec 6uy (vec [ cat [ [| i32t; 0x01uy; 0x41uy |]; lebI32 0; [| 0x0Buy |] ] ])
            sec 7uy (vec [ expFunc "get" 0; expFunc "post" 1; expFunc "seen" 2 ])
            sec 10uy (vec [
                codeBody [] (opI32Const 42)
                codeBody [] (cat [ opLocalGet 0; [| 0x24uy; 0x00uy |] ])
                codeBody [] [| 0x23uy; 0x00uy |]
            ])
        ]
    let prComp =
        buildComponent [
            compTypeSec [ cat [ [| 0x40uy; 0x00uy; 0x00uy; 0x7Auy |] ] ]
            compCoreModSec prCore
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [
                compAliasCoreExport 0x00uy 0 "get"
                compAliasCoreExport 0x00uy 0 "post"
                compAliasCoreExport 0x00uy 0 "seen"
            ]
            compCanonSec [
                compCanonLift 0 [ cat [ [| 0x05uy |]; lebU32 1u ] ] 0
                compCanonLift 2 [] 0
            ]
            compExportSec [
                compExport false "get" 0x01uy 0
                compExport false "seen" 0x01uy 1
            ]
        ]
    let hostPr = createHost emptyCapabilities
    match instantiateComponent hostPr prComp 10000 1 with
    | Ok lc ->
        let v = match callComponentExport lc "get" [||] 10000 with Ok r -> r.ReturnValue | _ -> -1L
        let s = match callComponentExport lc "seen" [||] 10000 with Ok r -> r.ReturnValue | _ -> -1L
        check "mm-canon-post-return" (v = 42L && s = 42L)
    | Err _ -> check "mm-canon-post-return" false

    // Fail-closed: ungranted import in multi-module component rejected BEFORE start executes
    let hostNoStdout = createHost emptyCapabilities
    check "mm-reject-ungranted-import" (match instantiateComponent hostNoStdout multiComp 10000 1 with Err NoSys -> true | _ -> false)

    // Fail-closed: self-cycles in core:instance & instance
    let selfCycleInst =
        buildComponent [
            compCoreModSec mainCore
            compCoreInstSec [ compCoreInstInstantiate 0 [ ("helper", 0) ] ]
        ]
    check "mm-reject-core-inst-self-cycle" (match instantiateComponent host selfCycleInst 10000 1 with Err Loop -> true | _ -> false)

    let selfCycleFromExp =
        buildComponent [
            compCoreInstSec [ compCoreInstFromExports [ ("self", 0x12uy, 0) ] ]
        ]
    check "mm-reject-core-fromexp-cycle" (match instantiateComponent host selfCycleFromExp 10000 1 with Err Loop -> true | _ -> false)

    let selfCycleCompInst =
        buildComponent [
            compInstSec [ compInstFromExports [ (false, "self", 0x05uy, None, 0) ] ]
        ]
    check "mm-reject-comp-inst-self-cycle" (match instantiateComponent host selfCycleCompInst 10000 1 with Err Loop -> true | _ -> false)

    // Fail-closed: bad/forward indices
    let badModIdx = buildComponent [ compCoreInstSec [ compCoreInstInstantiate 5 [] ] ]
    check "mm-reject-bad-mod-idx" (match instantiateComponent host badModIdx 10000 1 with Err Inval -> true | _ -> false)

    let badArgIdx = buildComponent [ compCoreModSec mainCore; compCoreInstSec [ compCoreInstInstantiate 0 [ ("helper", 9) ] ] ]
    check "mm-reject-bad-arg-idx" (match instantiateComponent host badArgIdx 10000 1 with Err Inval -> true | _ -> false)

    let badAliasIdx = buildComponent [ compAliasSec [ compAliasCoreExport 0x00uy 3 "x" ] ]
    check "mm-reject-bad-alias-idx" (match instantiateComponent host badAliasIdx 10000 1 with Err Inval -> true | _ -> false)

    let badOuterAlias = buildComponent [ compAliasSec [ compAliasOuter 0x03uy None 1 0 ] ]
    check "mm-reject-outer-alias-depth" (match parseComponent badOuterAlias with Err Inval -> true | _ -> false)

    let badAliasSortMismatch = buildComponent [ compAliasSec [ [| 0x01uy; 0x01uy; 0x00uy; 0x01uy; 0x61uy |] ] ]
    check "mm-reject-alias-sort-mismatch" (match parseComponent badAliasSortMismatch with Err Inval -> true | _ -> false)

    // Fail-closed: missing export name & signature mismatch
    let missingExp =
        buildComponent [
            compCoreInstSec [ compCoreInstFromExports [] ]
            compCoreModSec mainCore
            compCoreInstSec [ compCoreInstInstantiate 0 [ ("helper", 0) ] ]
        ]
    check "mm-reject-missing-export" (match instantiateComponent host missingExp 10000 1 with Err NoEnt -> true | _ -> false)

    let wrongSigMod = buildWasm [ funcType [] [ i32t ] ] [] [ 0 ] 0 0 [ expFunc "compute" 0 ] [ codeBody [] (opI32Const 1) ] []
    let sigMismatch =
        buildComponent [
            compCoreModSec wrongSigMod
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compCoreModSec mainCore
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("helper", 0) ] ]
        ]
    check "mm-reject-sig-mismatch" (match instantiateComponent host sigMismatch 10000 1 with Err Inval -> true | _ -> false)

    // Fail-closed: duplicate start, bad start func/value idx, trapping start
    let dupStart = buildComponent [ compStartSec 0 [] 0; compStartSec 0 [] 0 ]
    check "mm-reject-dup-start" (match parseComponent dupStart with Err Inval -> true | _ -> false)

    let badStartFunc = buildComponent [ compStartSec 3 [] 0 ]
    check "mm-reject-bad-start-func" (match instantiateComponent host badStartFunc 10000 1 with Err Inval -> true | _ -> false)

    let badStartVal =
        buildComponent [
            compTypeSec [ [| 0x40uy; 0x00uy; 0x01uy; 0x00uy |] ]
            compCoreModSec (buildWasm [ funcType [] [] ] [] [ 0 ] 0 0 [ expFunc "s" 0 ] [ codeBody [] [||] ] [])
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [ compAliasCoreExport 0x00uy 0 "s" ]
            compCanonSec [ compCanonLift 0 [] 0 ]
            compStartSec 0 [ 7 ] 0
        ]
    check "mm-reject-bad-start-val" (match instantiateComponent host badStartVal 10000 1 with Err Inval -> true | _ -> false)

    let trapStart =
        buildComponent [
            compTypeSec [ [| 0x40uy; 0x00uy; 0x01uy; 0x00uy |] ]
            compCoreModSec (buildWasm [ funcType [] [] ] [] [ 0 ] 0 0 [ expFunc "boom" 0 ] [ codeBody [] (cat [ opI32Const 1; opI32Const 0; opI32DivS; opDrop ]) ] [])
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [ compAliasCoreExport 0x00uy 0 "boom" ]
            compCanonSec [ compCanonLift 0 [] 0 ]
            compStartSec 0 [] 0
        ]
    check "mm-start-trap-fails-inst" (match instantiateComponent host trapStart 10000 1 with Err Inval -> true | _ -> false)

    // Fail-closed: canon lift/lower invalid options & bad core:type / trailing bytes
    let badLowerPostRet =
        buildComponent [
            compTypeSec [ [| 0x40uy; 0x00uy; 0x01uy; 0x00uy |] ]
            compCoreModSec (buildWasm [ funcType [] [] ] [] [ 0 ] 0 0 [ expFunc "s" 0 ] [ codeBody [] [||] ] [])
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [ compAliasCoreExport 0x00uy 0 "s" ]
            compCanonSec [
                compCanonLift 0 [] 0
                compCanonLower 0 [ cat [ [| 0x05uy |]; lebU32 0u ] ]
            ]
        ]
    check "mm-reject-lower-post-return" (match instantiateComponent host badLowerPostRet 10000 1 with Err Inval -> true | _ -> false)

    let badCoreTypeLim = buildComponent [ compCoreTypeSec [ compCoreTypeMod [ cat [ [| 0x00uy |]; wasmName "m"; wasmName "f"; [| 0x02uy; 0x01uy; 0x05uy; 0x02uy |] ] ] ] ]
    check "mm-reject-coretype-bad-limits" (match parseComponent badCoreTypeLim with Err Inval -> true | _ -> false)

    let badCoreInstSort = buildComponent [ compCoreInstSec [ cat [ [| 0x00uy; 0x00uy; 0x01uy |]; wasmName "a"; [| 0x00uy; 0x00uy |] ] ] ]
    check "mm-reject-coreinst-bad-arg-sort" (match parseComponent badCoreInstSort with Err Inval -> true | _ -> false)

    let trailStart = buildComponent [ (9uy, [| 0x00uy; 0x00uy; 0x00uy; 0xFFuy |]) ]
    check "mm-reject-start-trailing" (match parseComponent trailStart with Err Inval -> true | _ -> false)

    revokeAll host
    check "mm-reject-revoked-host" (match instantiateComponent host multiComp 10000 1 with Err Perm -> true | _ -> false)

// ============================================================================
// 15. Wave 2: Canonical ABI record / variant / enum / flags Layouts & Traps
// ============================================================================

let testCanonicalAbiWave2 () =
    let mem = Array.zeroCreate<byte> 4096
    let bump = match createCabiBump 512 3072 4096 with Ok b -> b | Err _ -> failwith "bump"
    let alloc = cabiAllocOfBump bump

    // --- record ---
    let recFields = [|
        { Name = "a"; Ty = CabiU8 }
        { Name = "b"; Ty = CabiU32 }
        { Name = "c"; Ty = CabiU8 }
        { Name = "d"; Ty = CabiU64 }
        { Name = "e"; Ty = CabiString }
        { Name = "f"; Ty = CabiList CabiU16 }
    |]
    let recTy = CabiRecord recFields
    check "cabi-rec-layout" (
        match cabiRecordLayout recFields, cabiLayout recTy with
        | Ok (struct (ra, rsz, offs)), Ok (struct (la, lsz)) ->
            ra = 8 && rsz = 40 && la = 8 && lsz = 40 && offs = [| 0; 4; 8; 16; 24; 32 |]
        | _ -> false)
    let recVal = [|
        { Name = "a"; Value = CValU8 0x5Auy }
        { Name = "b"; Value = CValU32 0x12345678u }
        { Name = "c"; Value = CValU8 0xFFuy }
        { Name = "d"; Value = CValU64 0x0102030405060708UL }
        { Name = "e"; Value = CValString "rec-ok-€" }
        { Name = "f"; Value = CValList [| CValU16 1; CValU16 258; CValU16 65535 |] }
    |]
    check "cabi-rec-roundtrip" (
        match cabiLowerRecord alloc mem 4096 recFields recVal 0, cabiLiftRecord mem 4096 recFields 0 with
        | Ok (), Ok got -> got = recVal
        | _ -> false)
    check "cabi-rec-empty-reject" (match cabiLayout (CabiRecord [||]) with Err Inval -> true | _ -> false)
    check "cabi-rec-bad-name-reject" (
        let bad = Array.copy recVal
        bad.[0] <- { Name = "wrong"; Value = CValU8 1uy }
        match cabiLowerRecord alloc mem 4096 recFields bad 0 with Err Inval -> true | _ -> false)
    check "cabi-rec-unaligned-reject" (match cabiLiftRecord mem 4096 recFields 4 with Err Inval -> true | _ -> false)
    check "cabi-rec-oob-reject" (match cabiLiftRecord mem 4096 recFields 4088 with Err Fault -> true | _ -> false)

    // --- variant (1-byte, 2-byte, and 4-byte discriminants!) ---
    let var1Cases = [|
        { Name = "none"; Payload = None }
        { Name = "byte"; Payload = Some CabiU8 }
        { Name = "big"; Payload = Some CabiU64 }
    |]
    let var1Ty = CabiVariant var1Cases
    check "cabi-var1-layout" (match cabiVariantLayout var1Cases, cabiLayout var1Ty with Ok (struct (8, 16, 1, 8)), Ok (struct (8, 16)) -> true | _ -> false)
    check "cabi-var1-rt-unit" (
        match cabiLowerVariant alloc mem 4096 var1Cases 0 None 48, cabiLiftVariant mem 4096 var1Cases 48 with
        | Ok (), Ok (struct (0, None)) -> true | _ -> false)
    check "cabi-var1-rt-u8" (
        match cabiLowerVariant alloc mem 4096 var1Cases 1 (Some (CValU8 0x77uy)) 48, cabiLiftVariant mem 4096 var1Cases 48 with
        | Ok (), Ok (struct (1, Some (CValU8 0x77uy))) -> true | _ -> false)
    check "cabi-var1-rt-u64" (
        match cabiLowerVariant alloc mem 4096 var1Cases 2 (Some (CValU64 0xDEADBEEFCAFEBABEUL)) 48, cabiLiftVariant mem 4096 var1Cases 48 with
        | Ok (), Ok (struct (2, Some (CValU64 0xDEADBEEFCAFEBABEUL))) -> true | _ -> false)
    mem.[48] <- 3uy
    check "cabi-var1-bad-disc" (match cabiLiftVariant mem 4096 var1Cases 48 with Err Inval -> true | _ -> false)
    check "cabi-var1-lower-bad-idx" (match cabiLowerVariant alloc mem 4096 var1Cases 3 None 48 with Err Inval -> true | _ -> false)
    check "cabi-var1-lower-bad-payload" (match cabiLowerVariant alloc mem 4096 var1Cases 0 (Some (CValU8 1uy)) 48 with Err Inval -> true | _ -> false)

    // 2-byte discriminant variant (257 cases)
    let var2Cases = Array.init 257 (fun i -> { Name = "c" + string i; Payload = if i = 256 then Some CabiU32 else None })
    check "cabi-var2-layout" (match cabiVariantLayout var2Cases, cabiLayout (CabiVariant var2Cases) with Ok (struct (4, 8, 2, 4)), Ok (struct (4, 8)) -> true | _ -> false)
    check "cabi-var2-rt" (
        match cabiLowerVariant alloc mem 4096 var2Cases 256 (Some (CValU32 0xABCD1234u)) 64, cabiLiftVariant mem 4096 var2Cases 64 with
        | Ok (), Ok (struct (256, Some (CValU32 0xABCD1234u))) -> true | _ -> false)
    BitConverter.GetBytes(257us).CopyTo(mem, 64)
    check "cabi-var2-bad-disc" (match cabiLiftVariant mem 4096 var2Cases 64 with Err Inval -> true | _ -> false)

    // 4-byte discriminant variant (65537 cases)
    let var4Cases = Array.init 65537 (fun i -> { Name = "k"; Payload = if i = 65536 then Some CabiU16 else None })
    check "cabi-var4-layout" (match cabiVariantLayout var4Cases, cabiLayout (CabiVariant var4Cases) with Ok (struct (4, 8, 4, 4)), Ok (struct (4, 8)) -> true | _ -> false)
    check "cabi-var4-rt" (
        match cabiLowerVariant alloc mem 4096 var4Cases 65536 (Some (CValU16 4321)) 80, cabiLiftVariant mem 4096 var4Cases 80 with
        | Ok (), Ok (struct (65536, Some (CValU16 4321))) -> true | _ -> false)
    BitConverter.GetBytes(65537u).CopyTo(mem, 80)
    check "cabi-var4-bad-disc" (match cabiLiftVariant mem 4096 var4Cases 80 with Err Inval -> true | _ -> false)
    check "cabi-var4-unaligned" (match cabiLiftVariant mem 4096 var4Cases 82 with Err Inval -> true | _ -> false)
    check "cabi-var4-oob" (match cabiLiftVariant mem 4096 var4Cases 4092 with Err Fault -> true | _ -> false)

    // --- enum (1-byte, 2-byte, 4-byte discriminants!) ---
    let enum1 = [| "red"; "green"; "blue"; "alpha" |]
    let enum2 = Array.create 257 "e"
    let enum4 = Array.create 65537 "e"
    check "cabi-enum-layouts" (
        match cabiLayout (CabiEnum enum1), cabiLayout (CabiEnum enum2), cabiLayout (CabiEnum enum4) with
        | Ok (struct (1, 1)), Ok (struct (2, 2)), Ok (struct (4, 4)) -> true | _ -> false)
    check "cabi-enum1-rt" (match cabiLowerEnum alloc mem 4096 enum1 3 96, cabiLiftEnum mem 4096 enum1 96 with Ok (), Ok 3 -> true | _ -> false)
    mem.[96] <- 4uy
    check "cabi-enum1-bad" (match cabiLiftEnum mem 4096 enum1 96 with Err Inval -> true | _ -> false)
    check "cabi-enum2-rt" (match cabiLowerEnum alloc mem 4096 enum2 256 98, cabiLiftEnum mem 4096 enum2 98 with Ok (), Ok 256 -> true | _ -> false)
    BitConverter.GetBytes(257us).CopyTo(mem, 98)
    check "cabi-enum2-bad" (match cabiLiftEnum mem 4096 enum2 98 with Err Inval -> true | _ -> false)
    check "cabi-enum2-unaligned" (match cabiLiftEnum mem 4096 enum2 99 with Err Inval -> true | _ -> false)
    check "cabi-enum4-rt" (match cabiLowerEnum alloc mem 4096 enum4 65536 100, cabiLiftEnum mem 4096 enum4 100 with Ok (), Ok 65536 -> true | _ -> false)
    BitConverter.GetBytes(65537u).CopyTo(mem, 100)
    check "cabi-enum4-bad" (match cabiLiftEnum mem 4096 enum4 100 with Err Inval -> true | _ -> false)
    check "cabi-enum-empty-reject" (match cabiLayout (CabiEnum [||]) with Err Inval -> true | _ -> false)

    // --- flags (1-byte, 2-byte, 4-byte, 8-byte!) ---
    let fl1 = Array.create 5 "f"
    let fl2 = Array.create 12 "f"
    let fl4 = Array.create 24 "f"
    let fl8 = Array.create 48 "f"
    let fl64 = Array.create 64 "f"
    check "cabi-flags-layouts" (
        match cabiLayout (CabiFlags fl1), cabiLayout (CabiFlags fl2), cabiLayout (CabiFlags fl4), cabiLayout (CabiFlags fl8) with
        | Ok (struct (1, 1)), Ok (struct (2, 2)), Ok (struct (4, 4)), Ok (struct (4, 8)) -> true | _ -> false)
    check "cabi-flags1-rt" (match cabiLowerFlags alloc mem 4096 fl1 0x15UL 112, cabiLiftFlags mem 4096 fl1 112 with Ok (), Ok 0x15UL -> true | _ -> false)
    check "cabi-flags1-lower-extra-bit" (match cabiLowerFlags alloc mem 4096 fl1 0x20UL 112 with Err Inval -> true | _ -> false)
    mem.[112] <- 0x20uy
    check "cabi-flags1-lift-extra-bit" (match cabiLiftFlags mem 4096 fl1 112 with Err Inval -> true | _ -> false)
    check "cabi-flags2-rt" (match cabiLowerFlags alloc mem 4096 fl2 0xA55UL 114, cabiLiftFlags mem 4096 fl2 114 with Ok (), Ok 0xA55UL -> true | _ -> false)
    BitConverter.GetBytes(0x1000us).CopyTo(mem, 114)
    check "cabi-flags2-lift-extra-bit" (match cabiLiftFlags mem 4096 fl2 114 with Err Inval -> true | _ -> false)
    check "cabi-flags4-rt" (match cabiLowerFlags alloc mem 4096 fl4 0x00C0FFEEUL 116, cabiLiftFlags mem 4096 fl4 116 with Ok (), Ok 0x00C0FFEEUL -> true | _ -> false)
    check "cabi-flags8-rt" (match cabiLowerFlags alloc mem 4096 fl8 0x0000ABCD12345678UL 120, cabiLiftFlags mem 4096 fl8 120 with Ok (), Ok 0x0000ABCD12345678UL -> true | _ -> false)
    BitConverter.GetBytes(0x00010000u).CopyTo(mem, 124)
    check "cabi-flags8-lift-extra-bit" (match cabiLiftFlags mem 4096 fl8 120 with Err Inval -> true | _ -> false)
    check "cabi-flags64-rt" (match cabiLowerFlags alloc mem 4096 fl64 0xFEDCBA9876543210UL 128, cabiLiftFlags mem 4096 fl64 128 with Ok (), Ok 0xFEDCBA9876543210UL -> true | _ -> false)
    check "cabi-flags-bounds-reject" (
        match cabiLayout (CabiFlags [||]), cabiLayout (CabiFlags (Array.create 65 "f")) with
        | Err Inval, Err Inval -> true | _ -> false)
    check "cabi-flags-unaligned-oob" (
        match cabiLiftFlags mem 4096 fl4 118, cabiLiftFlags mem 4096 fl8 4092 with
        | Err Inval, Err Fault -> true | _ -> false)

    // Nested composite: list<result<record, variant>>
    let nestedTy = CabiList (CabiResult (Some (CabiRecord [| { Name = "tag"; Ty = CabiEnum enum1 }; { Name = "perms"; Ty = CabiFlags fl2 } |]), Some var1Ty))
    let nestedVal =
        CValList [|
            CValResultOk (Some (CValRecord [| { Name = "tag"; Value = CValEnum 2 }; { Name = "perms"; Value = CValFlags 0x0F0FUL } |]))
            CValResultErr (Some (CValVariant (2, Some (CValU64 99UL))))
        |]
    check "cabi-nested-composite-rt" (
        match cabiLower alloc mem 4096 nestedTy nestedVal 144, cabiLift mem 4096 nestedTy 144 with
        | Ok (), Ok got -> got = nestedVal
        | _ -> false)

// ============================================================================
// 16. Wave 3: Nested Component Instantiation, Outer Aliases & Resource Tables
// ============================================================================

let compCanonOptMem (idx: int) = cat [ [| 0x03uy |]; lebU32 (uint32 idx) ]
let compCanonOptRealloc (idx: int) = cat [ [| 0x04uy |]; lebU32 (uint32 idx) ]
let compCanonOptPostRet (idx: int) = cat [ [| 0x05uy |]; lebU32 (uint32 idx) ]

let testNestedComponentExecution () =
    // Outer core module 0 ("baseMod"): exports base_val() -> i32 (= 100)
    let baseMod =
        buildWasm
            [ funcType [] [ i32t ] ]
            []
            [ 0 ] 0 0
            [ expFunc "base_val" 0 ]
            [ codeBody [] (opI32Const 100) ]
            []

    // Outer helper module 1 ("scalerMod"): exports scale(x: i32) -> i32 (= x * 3)
    let scalerMod =
        buildWasm
            [ funcType [ i32t ] [ i32t ] ]
            []
            [ 0 ] 0 0
            [ expFunc "scale" 0 ]
            [ codeBody [] (cat [ opLocalGet 0; opI32Const 3; [| 0x6Cuy |] ]) ]
            []

    // Child core module: imports "scaler"::"scale"(i32)->i32 and "base"::"base_val"()->i32
    // global[0]: mut i32 (initialized to 5 by child start hook `init`)
    // exports: "init"(), "compute"(i32)->i32 (= scale(x) + base_val() + global[0]), "bump"()->i32
    let childCore =
        cat [
            [| 0x00uy; 0x61uy; 0x73uy; 0x6Duy; 0x01uy; 0x00uy; 0x00uy; 0x00uy |]
            sec 1uy (vec [
                funcType [ i32t ] [ i32t ]
                funcType [] [ i32t ]
                funcType [] []
            ])
            sec 2uy (vec [
                impFunc "scaler" "scale" 0
                impFunc "base" "base_val" 1
            ])
            sec 3uy (vec [ lebU32 2u; lebU32 0u; lebU32 1u ])
            sec 6uy (vec [ cat [ [| i32t; 0x01uy; 0x41uy |]; lebI32 0; [| 0x0Buy |] ] ])
            sec 7uy (vec [ expFunc "init" 2; expFunc "compute" 3; expFunc "bump" 4 ])
            sec 10uy (vec [
                // init: global[0] = 5
                codeBody [] (cat [ opI32Const 5; [| 0x24uy; 0x00uy |] ])
                // compute(x): scale(x) + base_val() + global[0]
                codeBody [] (cat [ opLocalGet 0; opCall 0; opCall 1; opI32Add; [| 0x23uy; 0x00uy |]; opI32Add ])
                // bump(): global[0] += 1; return global[0]
                codeBody [] (cat [ [| 0x23uy; 0x00uy |]; opI32Const 1; opI32Add; [| 0x24uy; 0x00uy |]; [| 0x23uy; 0x00uy |] ])
            ])
        ]

    // Nested component (depth 1):
    //   - outer alias 1 comp:type 0 -> type[0] (func(i32)->i32)
    //   - outer alias 1 core:module 0 -> coreMod[0] (baseMod!)
    //   - imports comp:func "scale" type 0 (provided by parent via CompInstInstantiate arg!)
    //   - type[1] = func()->()
    //   - canon lower compFunc[0] -> coreFunc[0]
    //   - core:instance[0] = from-exports { "scale": coreFunc[0] }
    //   - core:instance[1] = instantiate outer-aliased coreMod[0] {}
    //   - core:module[1] = childCore
    //   - core:instance[2] = instantiate childCore { "scaler": coreInst[0], "base": coreInst[1] }
    //   - alias core:export coreInst[2] "init", "compute", "bump"
    //   - canon lift init -> compFunc[1]; start compFunc[1]
    //   - canon lift compute -> compFunc[2]; canon lift bump -> compFunc[3]
    //   - exports "compute" (compFunc[2]), "bump" (compFunc[3])
    let childComp =
        buildComponent [
            compAliasSec [
                compAliasOuter 0x03uy None 1 0
                compAliasOuter 0x00uy (Some 0x11uy) 1 0
            ]
            compImportSec [ compImportFunc false "scale" 0 ]
            compTypeSec [
                [| 0x40uy; 0x00uy; 0x01uy; 0x00uy |]
                [| 0x40uy; 0x00uy; 0x00uy; 0x7Auy |]
            ]
            compCanonSec [ compCanonLower 0 [] ]
            compCoreInstSec [
                compCoreInstFromExports [ ("scale", 0x00uy, 0) ]
                compCoreInstInstantiate 0 []
            ]
            compCoreModSec childCore
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("scaler", 0); ("base", 1) ] ]
            compAliasSec [
                compAliasCoreExport 0x00uy 2 "init"
                compAliasCoreExport 0x00uy 2 "compute"
                compAliasCoreExport 0x00uy 2 "bump"
            ]
            compCanonSec [
                compCanonLift 1 [] 1
                compCanonLift 2 [] 0
                compCanonLift 3 [] 2
            ]
            compStartSec 1 [] 0
            compExportSec [
                compExport false "compute" 0x01uy 2
                compExport false "bump" 0x01uy 3
            ]
        ]

    // Parent component instantiates childComp TWICE: "childA" and "childB"!
    // Also aliases "compute" out of childA as top-level export "compute-a".
    let parentComp =
        buildComponent [
            // type 0 = func(x: u32) -> u32
            compTypeSec [ cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x7Auy; 0x00uy; 0x7Auy |] ] ]
            // core:module 0 = baseMod, core:module 1 = scalerMod
            compCoreModSec baseMod
            compCoreModSec scalerMod
            // core:instance 0 = instantiate scalerMod
            compCoreInstSec [ compCoreInstInstantiate 1 [] ]
            // alias core:export coreInst[0] "scale" -> coreFunc[0]
            compAliasSec [ compAliasCoreExport 0x00uy 0 "scale" ]
            // canon lift coreFunc[0] type 0 -> compFunc[0]
            compCanonSec [ compCanonLift 0 [] 0 ]
            // nested component 0 = childComp
            compNestedSec childComp
            // instance 0 = instantiate childComp { "scale": compFunc[0] } (childA)
            // instance 1 = instantiate childComp { "scale": compFunc[0] } (childB)
            compInstSec [
                compInstInstantiate 0 [ ("scale", 0x01uy, None, 0) ]
                compInstInstantiate 0 [ ("scale", 0x01uy, None, 0) ]
            ]
            // alias export compInst[0] "compute" -> compFunc[1]
            compAliasSec [ compAliasExport 0x01uy 0 "compute" ]
            compExportSec [
                compExport false "childA" 0x05uy 0
                compExport false "childB" 0x05uy 1
                compExport false "compute-a" 0x01uy 1
                compExport false "parent-scale" 0x01uy 0
            ]
        ]

    let host = createHost { emptyCapabilities with Clock = Some (makeTestClock ()) }
    match instantiateComponent host parentComp 50000 2 with
    | Err e ->
        printfn "nested instantiate err: %A" e
        check "nested-inst-ok" false
    | Ok lc ->
        // 1 scalerMod + (baseMod + childCore) * 2 = 5 independent core Wasm instances!
        check "nested-wasm-inst-count" (componentWasmInstanceCount lc = 5)
        // scale(10) + base_val() + init_global(5) = 30 + 100 + 5 = 135
        check "nested-childA-compute" (
            match callComponentInstanceExport lc "childA" "compute" [| 10L |] 10000 with
            | Ok r -> r.ReturnValue = 135L | _ -> false)
        // AliasExport from childA re-exported on parent!
        check "nested-alias-export-compute-a" (
            match callComponentExport lc "compute-a" [| 4L |] 10000 with
            | Ok r -> r.ReturnValue = 117L | _ -> false) // 12 + 100 + 5 = 117
        // Isolated mutable state: bump childA twice, childB must still be at global=5!
        check "nested-childA-bump1" (match callComponentInstanceExport lc "childA" "bump" [||] 10000 with Ok r -> r.ReturnValue = 6L | _ -> false)
        check "nested-childA-bump2" (match callComponentInstanceExport lc "childA" "bump" [||] 10000 with Ok r -> r.ReturnValue = 7L | _ -> false)
        check "nested-childB-isolated" (match callComponentInstanceExport lc "childB" "compute" [| 10L |] 10000 with Ok r -> r.ReturnValue = 135L | _ -> false)
        check "nested-childA-updated" (match callComponentInstanceExport lc "childA" "compute" [| 10L |] 10000 with Ok r -> r.ReturnValue = 137L | _ -> false)

        // Per-instance resource ownership tables & isolation!
        let parentOid = componentOwnerId lc
        let oidA = match componentInstanceOwnerId lc "childA" with Ok id -> id | Err _ -> -1
        let oidB = match componentInstanceOwnerId lc "childB" with Ok id -> id | Err _ -> -1
        check "nested-distinct-owners" (parentOid > 0 && oidA > parentOid && oidB > parentOid && oidA <> oidB)

        let hHost = match ioCreateInputStream host (createMemInputStream (encUtf8 "HOST")) with Ok h -> h | Err _ -> failwith "hHost"
        let hParent = match ioCreateInputStream host (createMemInputStream (encUtf8 "PARENT")) with Ok h -> h | Err _ -> failwith "hParent"
        let hChildA = match ioCreateInputStream host (createMemInputStream (encUtf8 "CHILDA")) with Ok h -> h | Err _ -> failwith "hChildA"
        let hChildAPoll = match ioSubscribeStream host hChildA with Ok h -> h | Err _ -> failwith "hChildAPoll"
        let hChildB = match ioCreateInputStream host (createMemInputStream (encUtf8 "CHILDB")) with Ok h -> h | Err _ -> failwith "hChildB"

        check "nested-transfer-owners" (
            match transferHandleOwner host hParent parentOid,
                  transferHandleOwner host hChildA oidA,
                  transferHandleOwner host hChildAPoll oidA,
                  transferHandleOwner host hChildB oidB with
            | Ok (), Ok (), Ok (), Ok () -> true | _ -> false)
        check "nested-owned-counts" (
            activeOwnedHandleCount host 0 = 1
            && activeOwnedHandleCount host parentOid = 1
            && activeOwnedHandleCount host oidA = 2
            && activeOwnedHandleCount host oidB = 1)

        // Revoke childA ONLY: drops hChildA & hChildAPoll, blocks childA calls; sibling/parent/host stay LIVE!
        check "nested-revoke-childA" (match revokeComponentInstance lc "childA" with Ok () -> true | _ -> false)
        check "nested-childA-dead" (not (isOwnerLive host oidA) && activeOwnedHandleCount host oidA = 0)
        check "nested-childA-handles-dropped" (
            match ioInputStreamRead host hChildA 4, ioPollableReady host hChildAPoll with
            | Err BadF, Err BadF -> true | _ -> false)
        check "nested-childA-export-blocked" (
            match callComponentInstanceExport lc "childA" "compute" [| 1L |] 10000 with
            | Err Perm -> true | _ -> false)
        // Sibling childB, parent, and root host are completely uncorrupted!
        check "nested-childB-still-live" (
            isOwnerLive host oidB
            && (match ioInputStreamRead host hChildB 6 with Ok b -> decUtf8 b = "CHILDB" | _ -> false)
            && (match callComponentInstanceExport lc "childB" "compute" [| 10L |] 10000 with Ok r -> r.ReturnValue = 135L | _ -> false))
        check "nested-parent-still-live" (
            isOwnerLive host parentOid
            && (match ioInputStreamRead host hParent 6 with Ok b -> decUtf8 b = "PARENT" | _ -> false)
            && (match callComponentExport lc "parent-scale" [| 5L |] 10000 with Ok r -> r.ReturnValue = 15L | _ -> false))

        // Revoke parent: cascades to childB & drops hParent + hChildB; root host stays LIVE!
        revokeComponent lc
        check "nested-parent-cascade" (
            not (isOwnerLive host parentOid)
            && not (isOwnerLive host oidB)
            && activeOwnedHandleCount host parentOid = 0
            && activeOwnedHandleCount host oidB = 0)
        check "nested-cascade-handles-dropped" (
            match ioInputStreamRead host hParent 1, ioInputStreamRead host hChildB 1 with
            | Err BadF, Err BadF -> true | _ -> false)
        check "nested-cascade-exports-blocked" (
            match callComponentInstanceExport lc "childB" "compute" [| 1L |] 10000,
                  callComponentExport lc "parent-scale" [| 1L |] 10000 with
            | Err Perm, Err Perm -> true | _ -> false)
        check "nested-host-owner0-still-live" (
            isOwnerLive host 0
            && (match ioInputStreamRead host hHost 4 with Ok b -> decUtf8 b = "HOST" | _ -> false))

    // Fail-closed: outer alias exceeding enclosing nesting depth inside nested component
    let badOuterChild =
        buildComponent [ compAliasSec [ compAliasOuter 0x03uy None 2 0 ] ]
    let badOuterParent =
        buildComponent [ compNestedSec badOuterChild ]
    check "nested-bad-outer-depth-reject" (
        match parseComponent badOuterParent with
        | Err Inval -> true | _ -> false)

    // Depth-2 nested instantiation (parent -> middle -> inner) with outer 2 alias!
    let innerComp =
        buildComponent [
            compAliasSec [ compAliasOuter 0x00uy (Some 0x11uy) 2 0 ] // baseMod from depth 0!
            compTypeSec [ [| 0x40uy; 0x00uy; 0x00uy; 0x7Auy |] ]
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [ compAliasCoreExport 0x00uy 0 "base_val" ]
            compCanonSec [ compCanonLift 0 [] 0 ]
            compExportSec [ compExport false "val" 0x01uy 0 ]
        ]
    let midComp =
        buildComponent [
            compNestedSec innerComp
            compInstSec [ compInstInstantiate 0 [] ]
            compAliasSec [ compAliasExport 0x01uy 0 "val" ]
            compExportSec [ compExport false "val" 0x01uy 0 ]
        ]
    let topComp =
        buildComponent [
            compCoreModSec baseMod
            compNestedSec midComp
            compInstSec [ compInstInstantiate 0 [] ]
            compExportSec [ compExport false "mid" 0x05uy 0 ]
        ]
    let host2 = createHost emptyCapabilities
    check "nested-depth2-outer2-exec" (
        match instantiateComponent host2 topComp 50000 1 with
        | Ok lc2 ->
            match callComponentInstanceExport lc2 "mid" "val" [||] 10000 with
            | Ok r -> r.ReturnValue = 100L | _ -> false
        | Err _ -> false)

// ============================================================================
// 17. Wave 3: Canonical ABI char / tuple & Unicode scalar validation
// ============================================================================

let testCanonicalAbiWave3 () =
    let mem = Array.zeroCreate<byte> 4096
    let bump = match createCabiBump 1024 2048 4096 with Ok b -> b | Err e -> failwith (sprintf "bump: %A" e)
    let alloc = cabiAllocOfBump bump

    // char layout: 4-byte aligned, 4 bytes wide
    check "cabi-char-layout" (match cabiLayout CabiChar with Ok (struct (4, 4)) -> true | _ -> false)
    // Valid Unicode scalar round-trips (incl. BMP boundaries & non-BMP emoji)
    for (label, cp) in [ ("nul", 0u); ("ascii", 0x41u); ("bmp-max-low", 0xD7FFu); ("bmp-euro", 0x20ACu); ("bmp-min-high", 0xE000u); ("emoji", 0x1F600u); ("max", 0x10FFFFu) ] do
        check ("cabi-char-rt-" + label) (
            match cabiLowerChar alloc mem 4096 cp 16, cabiLiftChar mem 4096 16 with
            | Ok (), Ok got -> got = cp | _ -> false)
    // Reject surrogates U+D800..U+DFFF and > U+10FFFF on both lower AND lift!
    for bad in [ 0xD800u; 0xDBFFu; 0xDC00u; 0xDFFFu; 0x110000u; 0xFFFFFFFFu ] do
        check (sprintf "cabi-char-lower-reject-%X" bad) (
            match cabiLowerChar alloc mem 4096 bad 16 with Err Inval -> true | _ -> false)
        BitConverter.GetBytes(bad).CopyTo(mem, 16)
        check (sprintf "cabi-char-lift-reject-%X" bad) (
            match cabiLiftChar mem 4096 16 with Err Inval -> true | _ -> false)
    check "cabi-char-unaligned-oob" (
        match cabiLiftChar mem 4096 18, cabiLiftChar mem 4096 4094 with
        | Err Inval, Err Fault -> true | _ -> false)

    // tuple layout with mixed alignment: (u8, u32, u8, u64) -> align 8, size 24, offs [0; 4; 8; 16]
    let tupTy = CabiTuple [| CabiU8; CabiU32; CabiU8; CabiU64 |]
    check "cabi-tuple-layout" (
        match cabiLayout tupTy, cabiTupleLayout [| CabiU8; CabiU32; CabiU8; CabiU64 |] with
        | Ok (struct (8, 24)), Ok (struct (8, 24, offs)) -> offs = [| 0; 4; 8; 16 |]
        | _ -> false)
    let tupVal = CValTuple [| CValU8 0xAAuy; CValU32 0x12345678u; CValU8 0x55uy; CValU64 0x0102030405060708UL |]
    check "cabi-tuple-rt" (
        match cabiLower alloc mem 4096 tupTy tupVal 32, cabiLift mem 4096 tupTy 32 with
        | Ok (), Ok got -> got = tupVal | _ -> false)
    // Complex tuple: (char, string, u8, list<u16>)
    let ctTy = CabiTuple [| CabiChar; CabiString; CabiU8; CabiList CabiU16 |]
    let ctVal = CValTuple [| CValChar 0x1F600u; CValString "rbt-os"; CValU8 7uy; CValList [| CValU16 100; CValU16 200; CValU16 300 |] |]
    check "cabi-tuple-complex-rt" (
        match cabiLower alloc mem 4096 ctTy ctVal 64, cabiLift mem 4096 ctTy 64 with
        | Ok (), Ok got -> got = ctVal | _ -> false)
    check "cabi-tuple-errors" (
        match cabiLayout (CabiTuple [||]),
              cabiLower alloc mem 4096 tupTy (CValTuple [| CValU8 1uy |]) 32,
              cabiLift mem 4096 tupTy 34,
              cabiLift mem 4096 tupTy 4088 with
        | Err Inval, Err Inval, Err Inval, Err Fault -> true | _ -> false)

    // Nested composite: list<tuple<char, option<record>>>
    let innerRec = CabiRecord [| { Name = "k"; Ty = CabiU32 }; { Name = "s"; Ty = CabiString } |]
    let nestTy = CabiList (CabiTuple [| CabiChar; CabiOption innerRec |])
    let nestVal =
        CValList [|
            CValTuple [| CValChar 0x41u; CValOption None |]
            CValTuple [| CValChar 0x20ACu; CValOption (Some (CValRecord [| { Name = "k"; Value = CValU32 42u }; { Name = "s"; Value = CValString "ok" } |])) |]
        |]
    check "cabi-tuple-nested-rt" (
        match cabiLower alloc mem 4096 nestTy nestVal 128, cabiLift mem 4096 nestTy 128 with
        | Ok (), Ok got -> got = nestVal | _ -> false)

    // cabiNeedsMem & cabiFlatType
    check "cabi-needs-mem" (
        not (cabiNeedsMem CabiChar)
        && not (cabiNeedsMem tupTy)
        && cabiNeedsMem CabiString
        && cabiNeedsMem ctTy
        && cabiNeedsMem nestTy)
    check "cabi-flat-types" (
        cabiFlatType CabiChar = Ok [| 0x7Fuy |]
        && cabiFlatType CabiString = Ok [| 0x7Fuy; 0x7Fuy |]
        && cabiFlatType (CabiList CabiU32) = Ok [| 0x7Fuy; 0x7Fuy |]
        && cabiFlatType CabiU64 = Ok [| 0x7Euy |]
        && cabiFlatType tupTy = Ok [| 0x7Fuy; 0x7Fuy; 0x7Fuy; 0x7Euy |]
        && cabiFlatType (CabiFlags (Array.create 32 "f")) = Ok [| 0x7Fuy |]
        && cabiFlatType (CabiFlags (Array.create 40 "f")) = Ok [| 0x7Fuy; 0x7Fuy |])

// ============================================================================
// 18. Wave 3: Automatic Typed `canon lift` / `canon lower` Marshaling
// ============================================================================

let testTypedCanonLiftLowerMarshaling () =
    // Shared core module A ("service"):
    //   memory 1..1
    //   global[0]: mut i32 = 256 (bump cursor)
    //   global[1]: mut i32 = 0   (post-return call counter)
    //   exports:
    //     "memory"
    //     "cabi_realloc"(oldPtr, oldSize, align, newSize) -> ptr
    //     "shout"(ptr, len) -> retptr   (allocs outBuf, copies ASCII uppercased, writes (outPtr, len) at retptr)
    //     "shout_post"(retptr) -> ()    (increments global[1])
    //     "post_count"() -> i32         (returns global[1])
    //     "sum_list"(ptr, count) -> i32 (sums u32 list elements)
    //     "make_rec"(a, ptr, len) -> retptr (writes record { count: u32, label: string } at retptr)
    //     "echo_char"(cp) -> i32
    let reallocBody =
        // locals: 0=oldPtr, 1=oldSize, 2=align, 3=newSize, 4=aligned
        codeBody [ (1, i32t) ] (cat [
            // aligned = (global[0] + (align - 1)) & (0 - align)
            [| 0x23uy; 0x00uy |]; opLocalGet 2; opI32Const 1; opI32Sub; opI32Add
            opI32Const 0; opLocalGet 2; opI32Sub; [| 0x71uy |] // i32.and
            opLocalTee 4
            // global[0] = aligned + newSize
            opLocalGet 3; opI32Add; [| 0x24uy; 0x00uy |]
            // return aligned
            opLocalGet 4
        ])

    let shoutBody =
        // params: 0=ptr, 1=len; locals: 2=outPtr, 3=i, 4=retPtr, 5=b
        codeBody [ (4, i32t) ] (cat [
            // outPtr = cabi_realloc(0, 0, 1, len)
            opI32Const 0; opI32Const 0; opI32Const 1; opLocalGet 1; opCall 0; opLocalSet 2
            // i = 0
            opI32Const 0; opLocalSet 3
            // loop while i < len
            opLoopVoid
            opLocalGet 3; opLocalGet 1; [| 0x48uy |] // i32.lt_s
            [| 0x04uy; 0x40uy |] // if
            // b = mem[ptr + i]
            opLocalGet 0; opLocalGet 3; opI32Add; [| 0x2Duy; 0x00uy; 0x00uy |] // i32.load8_u
            opLocalTee 5
            // if b >= 'a' (97) && b <= 'z' (122) then b = b - 32
            opI32Const 97; [| 0x4Euy |] // i32.ge_s
            opLocalGet 5; opI32Const 122; [| 0x4Cuy |] // i32.le_s
            [| 0x71uy |] // i32.and
            [| 0x04uy; 0x40uy |]
            opLocalGet 5; opI32Const 32; opI32Sub; opLocalSet 5
            opEnd
            // mem[outPtr + i] = b
            opLocalGet 2; opLocalGet 3; opI32Add; opLocalGet 5; [| 0x3Auy; 0x00uy; 0x00uy |] // i32.store8
            // i = i + 1; br 1 (continue loop)
            opLocalGet 3; opI32Const 1; opI32Add; opLocalSet 3
            opBr 1
            opEnd
            opEnd
            // retPtr = cabi_realloc(0, 0, 4, 8)
            opI32Const 0; opI32Const 0; opI32Const 4; opI32Const 8; opCall 0; opLocalSet 4
            opLocalGet 4; opLocalGet 2; opI32Store 0
            opLocalGet 4; opLocalGet 1; opI32Store 4
            opLocalGet 4
        ])

    let sumListBody =
        // params: 0=ptr, 1=count; locals: 2=i, 3=acc
        codeBody [ (2, i32t) ] (cat [
            opI32Const 0; opLocalSet 2
            opI32Const 0; opLocalSet 3
            opLoopVoid
            opLocalGet 2; opLocalGet 1; [| 0x48uy |]
            [| 0x04uy; 0x40uy |]
            opLocalGet 3
            opLocalGet 0; opLocalGet 2; opI32Const 4; [| 0x6Cuy |]; opI32Add; opI32Load 0
            opI32Add; opLocalSet 3
            opLocalGet 2; opI32Const 1; opI32Add; opLocalSet 2
            opBr 1
            opEnd
            opEnd
            opLocalGet 3
        ])

    let makeRecBody =
        // params: 0=a, 1=ptr, 2=len; locals: 3=retPtr
        codeBody [ (1, i32t) ] (cat [
            // retPtr = cabi_realloc(0, 0, 4, 12)
            opI32Const 0; opI32Const 0; opI32Const 4; opI32Const 12; opCall 0; opLocalSet 3
            opLocalGet 3; opLocalGet 0; opI32Store 0 // count
            opLocalGet 3; opLocalGet 1; opI32Store 4 // label.ptr
            opLocalGet 3; opLocalGet 2; opI32Store 8 // label.len
            opLocalGet 3
        ])

    let svcMod =
        cat [
            [| 0x00uy; 0x61uy; 0x73uy; 0x6Duy; 0x01uy; 0x00uy; 0x00uy; 0x00uy |]
            sec 1uy (vec [
                funcType [ i32t; i32t; i32t; i32t ] [ i32t ] // 0: realloc
                funcType [ i32t; i32t ] [ i32t ]             // 1: shout / sum_list
                funcType [ i32t ] []                         // 2: shout_post
                funcType [] [ i32t ]                         // 3: post_count
                funcType [ i32t; i32t; i32t ] [ i32t ]       // 4: make_rec
                funcType [ i32t ] [ i32t ]                   // 5: echo_char
            ])
            sec 3uy (vec [ lebU32 0u; lebU32 1u; lebU32 2u; lebU32 3u; lebU32 1u; lebU32 4u; lebU32 5u ])
            memSec 1 1
            sec 6uy (vec [
                cat [ [| i32t; 0x01uy; 0x41uy |]; lebI32 256; [| 0x0Buy |] ]
                cat [ [| i32t; 0x01uy; 0x41uy |]; lebI32 0; [| 0x0Buy |] ]
            ])
            sec 7uy (vec [
                expMem "memory" 0
                expFunc "cabi_realloc" 0
                expFunc "shout" 1
                expFunc "shout_post" 2
                expFunc "post_count" 3
                expFunc "sum_list" 4
                expFunc "make_rec" 5
                expFunc "echo_char" 6
            ])
            sec 10uy (vec [
                reallocBody
                shoutBody
                codeBody [] (cat [ [| 0x23uy; 0x01uy |]; opI32Const 1; opI32Add; [| 0x24uy; 0x01uy |] ])
                codeBody [] [| 0x23uy; 0x01uy |]
                sumListBody
                makeRecBody
                codeBody [] (opLocalGet 0)
            ])
        ]

    // Caller core module B ("client"):
    //   imports:
    //     "svc"::"shout"(ptr, len, retptr) -> ()
    //     "svc"::"sum_list"(ptr, count) -> i32
    //   memory 1..1: "wasm32" at offset 16, u32 array [5, 15, 25] at offset 64
    //   global[0]: mut i32 = 512 (bump cursor)
    //   exports: "memory", "cabi_realloc", "run_shout"()->i32, "run_sum"()->i32, "run_bad_ptr"()->i32, "run_bad_utf8"()->i32
    let badUtf8Data = [| 0xFFuy; 0xFEuy |]
    let clientMod =
        cat [
            [| 0x00uy; 0x61uy; 0x73uy; 0x6Duy; 0x01uy; 0x00uy; 0x00uy; 0x00uy |]
            sec 1uy (vec [
                funcType [ i32t; i32t; i32t ] []             // 0: imported shout(ptr,len,retptr)->()
                funcType [ i32t; i32t ] [ i32t ]             // 1: imported sum_list(ptr,count)->i32
                funcType [ i32t; i32t; i32t; i32t ] [ i32t ] // 2: realloc
                funcType [] [ i32t ]                         // 3: run_*
            ])
            sec 2uy (vec [
                impFunc "svc" "shout" 0
                impFunc "svc" "sum_list" 1
            ])
            sec 3uy (vec [ lebU32 2u; lebU32 3u; lebU32 3u; lebU32 3u; lebU32 3u ])
            memSec 1 1
            sec 6uy (vec [ cat [ [| i32t; 0x01uy; 0x41uy |]; lebI32 512; [| 0x0Buy |] ] ])
            sec 7uy (vec [
                expMem "memory" 0
                expFunc "cabi_realloc" 2
                expFunc "run_shout" 3
                expFunc "run_sum" 4
                expFunc "run_bad_ptr" 5
                expFunc "run_bad_utf8" 6
            ])
            sec 10uy (vec [
                // cabi_realloc (func 2)
                codeBody [ (1, i32t) ] (cat [
                    [| 0x23uy; 0x00uy |]; opLocalGet 2; opI32Const 1; opI32Sub; opI32Add
                    opI32Const 0; opLocalGet 2; opI32Sub; [| 0x71uy |]
                    opLocalTee 4
                    opLocalGet 3; opI32Add; [| 0x24uy; 0x00uy |]
                    opLocalGet 4
                ])
                // run_shout: calls svc::shout(16, 6, 128), reads outPtr=i32[128], packs first+last+len = (b0<<16)|(b5<<8)|len
                codeBody [ (2, i32t) ] (cat [
                    opI32Const 16; opI32Const 6; opI32Const 128; opCall 0
                    opI32Const 128; opI32Load 0; opLocalSet 0
                    opI32Const 128; opI32Load 4; opLocalSet 1
                    opLocalGet 0; [| 0x2Duy; 0x00uy; 0x00uy |]; opI32Const 16; [| 0x74uy |] // 'W' << 16
                    opLocalGet 0; opI32Const 5; opI32Add; [| 0x2Duy; 0x00uy; 0x00uy |]; opI32Const 8; [| 0x74uy |] // '2' << 8
                    [| 0x72uy |]
                    opLocalGet 1
                    [| 0x72uy |]
                ])
                // run_sum: calls svc::sum_list(64, 3) -> 45
                codeBody [] (cat [ opI32Const 64; opI32Const 3; opCall 1 ])
                // run_bad_ptr: calls svc::shout(65534, 16, 128) -> Fault!
                codeBody [] (cat [ opI32Const 65534; opI32Const 16; opI32Const 128; opCall 0; opI32Const 0 ])
                // run_bad_utf8: calls svc::shout(96, 2, 128) -> Inval!
                codeBody [] (cat [ opI32Const 96; opI32Const 2; opI32Const 128; opCall 0; opI32Const 0 ])
            ])
            sec 11uy (vec [
                dataSeg 16 (encUtf8 "wasm32")
                dataSeg 64 (cat [ BitConverter.GetBytes(5u); BitConverter.GetBytes(15u); BitConverter.GetBytes(25u) ])
                dataSeg 96 badUtf8Data
            ])
        ]

    // Component wiring svcMod + clientMod with typed canon lift/lower + post-return!
    let typedComp =
        buildComponent [
            // Component types:
            //   0: func(s: string) -> string
            //   1: list<u32>
            //   2: func(xs: list<u32>) -> u32
            //   3: record { count: u32, label: string }
            //   4: func(a: u32, s: string) -> record
            //   5: func(c: char) -> char
            //   6: func() -> u32
            compTypeSec [
                cat [ [| 0x40uy; 0x01uy |]; wasmName "s"; [| 0x73uy; 0x00uy; 0x73uy |] ]
                [| 0x70uy; 0x79uy |]
                cat [ [| 0x40uy; 0x01uy |]; wasmName "xs"; lebI32 1; [| 0x00uy; 0x79uy |] ]
                cat [ [| 0x72uy; 0x02uy |]; wasmName "count"; [| 0x79uy |]; wasmName "label"; [| 0x73uy |] ]
                cat [ [| 0x40uy; 0x02uy |]; wasmName "a"; [| 0x79uy |]; wasmName "s"; [| 0x73uy; 0x00uy |]; lebI32 3 ]
                cat [ [| 0x40uy; 0x01uy |]; wasmName "c"; [| 0x74uy; 0x00uy; 0x74uy |] ]
                [| 0x40uy; 0x00uy; 0x00uy; 0x79uy |]
            ]
            // core:module 0 = svcMod, core:module 1 = clientMod
            compCoreModSec svcMod
            compCoreModSec clientMod
            // core:instance 0 = instantiate svcMod
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            // core aliases from svcMod:
            //   mem[0]  = memory
            //   func[0] = cabi_realloc
            //   func[1] = shout
            //   func[2] = shout_post
            //   func[3] = post_count
            //   func[4] = sum_list
            //   func[5] = make_rec
            //   func[6] = echo_char
            compAliasSec [
                compAliasCoreExport 0x02uy 0 "memory"
                compAliasCoreExport 0x00uy 0 "cabi_realloc"
                compAliasCoreExport 0x00uy 0 "shout"
                compAliasCoreExport 0x00uy 0 "shout_post"
                compAliasCoreExport 0x00uy 0 "post_count"
                compAliasCoreExport 0x00uy 0 "sum_list"
                compAliasCoreExport 0x00uy 0 "make_rec"
                compAliasCoreExport 0x00uy 0 "echo_char"
            ]
            // canon lifts on svcMod:
            //   compFunc[0] = lift shout [memory 0, realloc 0, post-return 2] type 0
            //   compFunc[1] = lift post_count [] type 6
            //   compFunc[2] = lift sum_list [memory 0, realloc 0] type 2
            //   compFunc[3] = lift make_rec [memory 0, realloc 0] type 4
            //   compFunc[4] = lift echo_char [] type 5
            compCanonSec [
                compCanonLift 1 [ compCanonOptMem 0; compCanonOptRealloc 0; compCanonOptPostRet 2 ] 0
                compCanonLift 3 [] 6
                compCanonLift 4 [ compCanonOptMem 0; compCanonOptRealloc 0 ] 2
                compCanonLift 5 [ compCanonOptMem 0; compCanonOptRealloc 0 ] 4
                compCanonLift 6 [] 5
            ]
            // Build dummy client instance? Wait: client needs lowered shout/sum_list
            // using CLIENT's own memory & cabi_realloc! We can instantiate a helper
            // allocator core instance OR pass client's exported memory? In Component Model
            // core:instance 1 instantiates clientMod with lowered imports that reference
            // a memory/realloc from a previously-instantiated instance (coreInst[0] here
            // models a separate caller memory/realloc host-shim module!).
            // Instantiate a second independent copy of svcMod's allocator? Even cleaner:
            // instantiate clientMod via an independent memory/realloc core module first!
            // coreMod 2: caller memory/realloc shim with initial data + read_res() -> 128
            compCoreModSec (buildWasm
                [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ]; funcType [] [ i32t ] ]
                []
                [ 0; 1 ] 1 1
                [ expMem "memory" 0; expFunc "cabi_realloc" 0; expFunc "read_res" 1 ]
                [ codeBody [ (1, i32t) ] (cat [
                    opI32Const 0; opI32Load 0
                    opLocalGet 2; opI32Const 1; opI32Sub; opI32Add
                    opI32Const 0; opLocalGet 2; opI32Sub; [| 0x71uy |]
                    opLocalTee 4
                    opI32Const 0; opLocalGet 4; opLocalGet 3; opI32Add; opI32Store 0
                    opLocalGet 4
                  ])
                  codeBody [] (opI32Const 128) ]
                [ dataSeg 0 (BitConverter.GetBytes(256u)); dataSeg 16 (encUtf8 "wasm32"); dataSeg 64 (cat [ BitConverter.GetBytes(5u); BitConverter.GetBytes(15u); BitConverter.GetBytes(25u) ]); dataSeg 96 badUtf8Data ])
            // core:instance 1 = instantiate callerMemMod (coreMod 2)
            compCoreInstSec [ compCoreInstInstantiate 2 [] ]
            // mem[1] = caller memory, func[7] = caller cabi_realloc, func[8] = read_res
            compAliasSec [
                compAliasCoreExport 0x02uy 1 "memory"
                compAliasCoreExport 0x00uy 1 "cabi_realloc"
                compAliasCoreExport 0x00uy 1 "read_res"
            ]
            // Lower compFunc[0] (shout) and compFunc[2] (sum_list) using caller mem[1] & realloc func[7]!
            //   func[9] = lower shout [memory 1, realloc 7]
            //   func[10] = lower sum_list [memory 1]
            //   compFunc[5] = lift read_res [memory 1] type 7 (func() -> string)
            compTypeSec [ [| 0x40uy; 0x00uy; 0x00uy; 0x73uy |] ]
            compCanonSec [
                compCanonLower 0 [ compCanonOptMem 1; compCanonOptRealloc 7 ]
                compCanonLower 2 [ compCanonOptMem 1 ]
                compCanonLift 8 [ compCanonOptMem 1 ] 7
            ]
            // core:instance 2 = from-exports { "shout": func[9], "sum_list": func[10] }
            compCoreInstSec [ compCoreInstFromExports [ ("shout", 0x00uy, 9); ("sum_list", 0x00uy, 10) ] ]
            // Instantiate clientMod (coreMod 1) wired to coreInst[2]!
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("svc", 2) ] ]
            compAliasSec [
                compAliasCoreExport 0x00uy 3 "run_shout"
                compAliasCoreExport 0x00uy 3 "run_sum"
                compAliasCoreExport 0x00uy 3 "run_bad_ptr"
                compAliasCoreExport 0x00uy 3 "run_bad_utf8"
            ]
            compCanonSec [
                compCanonLift 11 [] 6
                compCanonLift 12 [] 6
                compCanonLift 13 [] 6
                compCanonLift 14 [] 6
            ]
            compExportSec [
                compExport false "shout" 0x01uy 0
                compExport false "post-count" 0x01uy 1
                compExport false "sum-list" 0x01uy 2
                compExport false "make-rec" 0x01uy 3
                compExport false "echo-char" 0x01uy 4
                compExport false "read-caller-res" 0x01uy 5
                compExport false "bridge-shout" 0x01uy 6
                compExport false "bridge-sum" 0x01uy 7
                compExport false "bridge-bad-ptr" 0x01uy 8
                compExport false "bridge-bad-utf8" 0x01uy 9
            ]
        ]

    let host = createHost emptyCapabilities
    match instantiateComponent host typedComp 100000 2 with
    | Err e ->
        printfn "typedComp instantiate err: %A" e
        check "typed-comp-inst-ok" false
    | Ok lc ->
        // Direct host <-> guest typed canon lift calls!
        check "typed-shout-string" (
            match callComponentExportTyped lc "shout" [| CValString "hello world" |] 50000 with
            | Ok (Some (CValString "HELLO WORLD")) -> true | _ -> false)
        check "typed-post-return-ran" (
            match callComponentExportTyped lc "post-count" [||] 10000 with
            | Ok (Some (CValU32 1u)) -> true | _ -> false)
        check "typed-shout-lone-surrogate-reject" (
            let bad = string (char 0xD800)
            match callComponentExportTyped lc "shout" [| CValString bad |] 10000 with
            | Err Inval -> true | _ -> false)
        check "typed-sum-list" (
            let xs = CValList [| CValU32 10u; CValU32 20u; CValU32 30u; CValU32 40u |]
            match callComponentExportTyped lc "sum-list" [| xs |] 50000 with
            | Ok (Some (CValU32 100u)) -> true | _ -> false)
        check "typed-sum-list-empty" (
            match callComponentExportTyped lc "sum-list" [| CValList [||] |] 10000 with
            | Ok (Some (CValU32 0u)) -> true | _ -> false)
        check "typed-make-rec" (
            match callComponentExportTyped lc "make-rec" [| CValU32 7u; CValString "rbt" |] 50000 with
            | Ok (Some (CValRecord fs)) ->
                fs.Length = 2
                && fs.[0].Name = "count" && fs.[0].Value = CValU32 7u
                && fs.[1].Name = "label" && fs.[1].Value = CValString "rbt"
            | _ -> false)
        check "typed-echo-char-ok" (
            match callComponentExportTyped lc "echo-char" [| CValChar 0x1F600u |] 10000 with
            | Ok (Some (CValChar 0x1F600u)) -> true | _ -> false)
        check "typed-echo-char-surrogate-reject" (
            match callComponentExportTyped lc "echo-char" [| CValChar 0xD800u |] 10000 with
            | Err Inval -> true | _ -> false)
        check "typed-echo-char-oor-reject" (
            match callComponentExportTyped lc "echo-char" [| CValChar 0x110000u |] 10000 with
            | Err Inval -> true | _ -> false)

        // Cross-module typed canon lower -> canon lift bridge!
        // Note: bridge-shout calls svc::shout(16, 6, 128) on callerMemMod's memory ("wasm32")
        // and runs svcMod's post-return hook (post_count goes 1 -> 2)!
        check "typed-bridge-sum-list" (
            match callComponentExportTyped lc "bridge-sum" [||] 50000 with
            | Ok (Some (CValU32 45u)) -> true | _ -> false)
        check "typed-bridge-bad-ptr-fault" (
            match callComponentExportTyped lc "bridge-bad-ptr" [||] 50000 with
            | Err Fault -> true | _ -> false)
        check "typed-bridge-bad-utf8-inval" (
            match callComponentExportTyped lc "bridge-bad-utf8" [||] 50000 with
            | Err Inval -> true | _ -> false)
        check "typed-bridge-shout-post-return" (
            let preCount = match callComponentExportTyped lc "post-count" [||] 10000 with Ok (Some (CValU32 c)) -> c | _ -> 999u
            let _ = callComponentExportTyped lc "bridge-shout" [||] 50000
            let postCount = match callComponentExportTyped lc "post-count" [||] 10000 with Ok (Some (CValU32 c)) -> c | _ -> 0u
            let gotStr = match callComponentExportTyped lc "read-caller-res" [||] 10000 with Ok (Some (CValString s)) -> s | _ -> ""
            postCount = preCount + 1u && gotStr = "WASM32")

    // Clean Err on missing CanonMemory / missing CanonRealloc / wrong realloc sig!
    let makeMissingOptsComp (opts: byte[] list) (resIsString: bool) (lowerOpts: byte[] list option) =
        let retTag = if resIsString then 0x73uy else 0x79uy
        let parts = ResizeArray<byte * byte[]>()
        parts.Add(compTypeSec [ cat [ [| 0x40uy; 0x01uy |]; wasmName "s"; [| 0x73uy; 0x00uy; retTag |] ] ])
        parts.Add(compCoreModSec svcMod)
        parts.Add(compCoreInstSec [ compCoreInstInstantiate 0 [] ])
        parts.Add(compAliasSec [
            compAliasCoreExport 0x02uy 0 "memory"
            compAliasCoreExport 0x00uy 0 "cabi_realloc"
            compAliasCoreExport 0x00uy 0 "shout"
            compAliasCoreExport 0x00uy 0 "sum_list"
        ])
        parts.Add(compCanonSec [ compCanonLift (if resIsString then 1 else 4) opts 0 ])
        match lowerOpts with
        | Some lo -> parts.Add(compCanonSec [ compCanonLower 0 lo ])
        | None -> ()
        buildComponent (Seq.toList parts)

    check "typed-missing-lift-mem-reject" (
        match instantiateComponent host (makeMissingOptsComp [] false None) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "typed-missing-lift-realloc-reject" (
        match instantiateComponent host (makeMissingOptsComp [ compCanonOptMem 0 ] false None) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "typed-missing-lower-mem-reject" (
        match instantiateComponent host (makeMissingOptsComp [ compCanonOptMem 0; compCanonOptRealloc 0 ] true (Some [])) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "typed-missing-lower-realloc-reject" (
        match instantiateComponent host (makeMissingOptsComp [ compCanonOptMem 0; compCanonOptRealloc 0 ] true (Some [ compCanonOptMem 0 ])) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "typed-bad-realloc-sig-reject" (
        // coreFunc[1] is shout (2 params), NOT cabi_realloc (4 params)!
        match instantiateComponent host (makeMissingOptsComp [ compCanonOptMem 0; compCanonOptRealloc 1 ] true None) 10000 1 with
        | Err Inval -> true | _ -> false)

// ============================================================================
// 19. Wave 4: Capability-Scoped Clocks & Random Gating
// ============================================================================

let testWave4ClocksAndRngGating () =
    // 1. Ungranted host: zero ambient clock/RNG access, deterministic Err Perm
    let hEmpty = createHost emptyCapabilities
    check "w4-empty-no-mono-flag" (not (hasMonotonicClockGrant hEmpty))
    check "w4-empty-no-wall-flag" (not (hasWallClockGrant hEmpty))
    check "w4-empty-no-rng-flag" (not (hasRandomGrant hEmpty))
    check "w4-empty-mono-now" (match clockMonotonicNow hEmpty with Err Perm -> true | _ -> false)
    check "w4-empty-mono-res" (match clockMonotonicResolution hEmpty with Err Perm -> true | _ -> false)
    check "w4-empty-wall-now" (match clockWallNow hEmpty with Err Perm -> true | _ -> false)
    check "w4-empty-wall-res" (match clockWallResolution hEmpty with Err Perm -> true | _ -> false)
    check "w4-empty-rng-0" (match randomBytes hEmpty 0 with Err Perm -> true | _ -> false)
    check "w4-empty-rng-8" (match randomBytes hEmpty 8 with Err Perm -> true | _ -> false)
    check "w4-empty-rng-u64" (match randomU64 hEmpty with Err Perm -> true | _ -> false)

    // Safe ungranted stubs directly return Err Perm
    let stubBuf = Array.zeroCreate<byte> 4
    check "w4-stub-mono-now" (match ungrantedMonotonicClockCap.NowNs () with Err Perm -> true | _ -> false)
    check "w4-stub-mono-res" (match ungrantedMonotonicClockCap.ResolutionNs () with Err Perm -> true | _ -> false)
    check "w4-stub-wall-now" (match ungrantedWallClockCap.NowNs () with Err Perm -> true | _ -> false)
    check "w4-stub-wall-res" (match ungrantedWallClockCap.ResolutionNs () with Err Perm -> true | _ -> false)
    check "w4-stub-rng" (match ungrantedRngCap.FillBytes stubBuf 0 4 with Err Perm -> true | _ -> false)

    // Ungranted resolution imports fail closed at Wasm instantiation
    let wasmMonoRes =
        buildWasm
            [ funcType [] [ i64t ] ]
            [ impFunc "wasi:clocks/monotonic-clock" "resolution" 0 ]
            [ 0 ] 0 0
            [ expFunc "res" 1 ]
            [ codeBody [] (opCall 0) ]
            []
    let wasmWallRes =
        buildWasm
            [ funcType [] [ i64t ] ]
            [ impFunc "wasi:clocks/wall-clock" "resolution" 0 ]
            [ 0 ] 0 0
            [ expFunc "res" 1 ]
            [ codeBody [] (opCall 0) ]
            []
    check "w4-wasm-ungranted-mono-res" (match runModule hEmpty wasmMonoRes "res" [||] 1000 0 with Err NoSys -> true | _ -> false)
    check "w4-wasm-ungranted-wall-res" (match runModule hEmpty wasmWallRes "res" [||] 1000 0 with Err NoSys -> true | _ -> false)

    // 2. Monotonic-only host (zero wall clock, zero RNG)
    let mutable monoTick = 5000L
    let monoOnly = createMonotonicClockCap (fun () -> monoTick <- monoTick + 100L; monoTick) 42L
    let hMono = createHost { emptyCapabilities with MonotonicClock = Some monoOnly }
    check "w4-mono-only-flags" (hasMonotonicClockGrant hMono && not (hasWallClockGrant hMono) && not (hasRandomGrant hMono))
    check "w4-mono-only-now" (match clockMonotonicNow hMono with Ok 5100L -> true | _ -> false)
    check "w4-mono-only-res" (match clockMonotonicResolution hMono with Ok 42L -> true | _ -> false)
    check "w4-mono-only-wall-denied" (match clockWallNow hMono with Err Perm -> true | _ -> false)
    check "w4-mono-only-wall-res-denied" (match clockWallResolution hMono with Err Perm -> true | _ -> false)
    check "w4-mono-only-rng-denied" (match randomU64 hMono with Err Perm -> true | _ -> false)
    check "w4-mono-only-wasm-res" (match runModule hMono wasmMonoRes "res" [||] 1000 0 with Ok r -> r.ReturnValue = 42L | _ -> false)
    check "w4-mono-only-wasm-wall-fail" (match runModule hMono wasmWallRes "res" [||] 1000 0 with Err NoSys -> true | _ -> false)
    let memP1 = Array.zeroCreate<byte> 64
    check "w4-mono-only-p1-mono-ok" (p1ClockTimeGet hMono memP1 64 1 0 = 0 && BitConverter.ToInt64(memP1, 0) = 5200L)
    check "w4-mono-only-p1-wall-perm" (p1ClockTimeGet hMono memP1 64 0 8 = errnoToInt Perm)
    // Timer pollable works with MonotonicClock-only host (explicit controllable clock)
    let mutable pollNow = 1000L
    let pollMono = createMonotonicClockCap (fun () -> pollNow) 1L
    let hPollMono = createHost { emptyCapabilities with MonotonicClock = Some pollMono }
    match ioClockSubscribeDuration hPollMono 50L with
    | Ok tp ->
        check "w4-mono-only-timer-pending" (match ioPollableReady hPollMono tp with Ok false -> true | _ -> false)
        pollNow <- 1050L
        check "w4-mono-only-timer-ready" (match ioPollableReady hPollMono tp with Ok true -> true | _ -> false)
        revokeClocks hPollMono
        check "w4-mono-revoked-timer-dead" (match ioPollableReady hPollMono tp with Err BadF -> true | _ -> false)
        check "w4-mono-revoked-now" (match clockMonotonicNow hPollMono with Err Perm -> true | _ -> false)
        check "w4-mono-revoked-flag" (not (hasMonotonicClockGrant hPollMono))
    | Err _ -> check "w4-mono-only-timer-create" false

    // 3. Wall-only host (zero monotonic clock, zero RNG)
    let wallOnly = createWallClockCap (fun () -> 1735000000000000000L) 1000L
    let hWall = createHost { emptyCapabilities with WallClock = Some wallOnly }
    check "w4-wall-only-flags" (not (hasMonotonicClockGrant hWall) && hasWallClockGrant hWall && not (hasRandomGrant hWall))
    check "w4-wall-only-now" (match clockWallNow hWall with Ok 1735000000000000000L -> true | _ -> false)
    check "w4-wall-only-res" (match clockWallResolution hWall with Ok 1000L -> true | _ -> false)
    check "w4-wall-only-mono-denied" (match clockMonotonicNow hWall with Err Perm -> true | _ -> false)
    check "w4-wall-only-mono-res-denied" (match clockMonotonicResolution hWall with Err Perm -> true | _ -> false)
    check "w4-wall-only-wasm-res" (match runModule hWall wasmWallRes "res" [||] 1000 0 with Ok r -> r.ReturnValue = 1000L | _ -> false)
    check "w4-wall-only-wasm-mono-fail" (match runModule hWall wasmMonoRes "res" [||] 1000 0 with Err NoSys -> true | _ -> false)
    check "w4-wall-only-p1-wall-ok" (p1ClockTimeGet hWall memP1 64 0 16 = 0 && BitConverter.ToInt64(memP1, 16) = 1735000000000000000L)
    check "w4-wall-only-p1-mono-perm" (p1ClockTimeGet hWall memP1 64 1 24 = errnoToInt Perm)

    // 4. RNG-only host with deterministic custom callback + max-bytes bound check
    let mockRng = createRngCap (fun dst off len ->
        if off < 0 || len < 0 || off + len > dst.Length then Err Inval
        else
            for i = 0 to len - 1 do
                dst.[off + i] <- byte ((i + 0xA0) &&& 0xFF)
            Ok ())
    let hRng = createHost { emptyCapabilities with Rng = Some mockRng }
    check "w4-rng-only-flags" (not (hasMonotonicClockGrant hRng) && not (hasWallClockGrant hRng) && hasRandomGrant hRng)
    check "w4-rng-mock-bytes" (
        match randomBytes hRng 4 with
        | Ok b -> b = [| 0xA0uy; 0xA1uy; 0xA2uy; 0xA3uy |]
        | Err _ -> false)
    check "w4-rng-mock-u64" (
        match randomU64 hRng with
        | Ok v -> v = 0xA7A6A5A4A3A2A1A0L
        | Err _ -> false)
    check "w4-rng-neg-inval" (match randomBytes hRng -1 with Err Inval -> true | _ -> false)
    check "w4-rng-max-ok" (match randomBytes hRng maxRandomRequestBytes with Ok b -> b.Length = maxRandomRequestBytes | _ -> false)
    check "w4-rng-over-max-inval" (match randomBytes hRng (maxRandomRequestBytes + 1) with Err Inval -> true | _ -> false)
    let wasmRngOver =
        buildWasm
            [ funcType [ i32t; i32t ] [ i32t ]; funcType [] [ i32t ] ]
            [ impFunc "wasi:random/random" "get-random-bytes" 0 ]
            [ 1 ] 2 2
            [ expFunc "over" 1 ]
            [ codeBody [] (cat [ opI32Const 0; opI32Const (maxRandomRequestBytes + 1); opCall 0 ]) ]
            []
    check "w4-rng-wasm-over-max-inval" (match runModule hRng wasmRngOver "over" [||] 1000 2 with Ok r -> r.ReturnValue = int64 (errnoToInt Inval) | _ -> false)
    revokeRandom hRng
    check "w4-rng-revoked-denied" (match randomBytes hRng 4 with Err Perm -> true | _ -> false)
    check "w4-rng-revoked-u64-denied" (match randomU64 hRng with Err Perm -> true | _ -> false)

    // 5. Checked callback errors propagate cleanly
    let errMono = createMonotonicClockCapChecked (fun () -> Err Io) (fun () -> Err Io)
    let errWall = createWallClockCapChecked (fun () -> Err Io) (fun () -> Err Io)
    let hErr = createHost { emptyCapabilities with MonotonicClock = Some errMono; WallClock = Some errWall }
    check "w4-checked-mono-err" (match clockMonotonicNow hErr with Err Io -> true | _ -> false)
    check "w4-checked-wall-err" (match clockWallResolution hErr with Err Io -> true | _ -> false)

// ============================================================================
// 20. Wave 4: canon resource.{new,drop,rep}, Ownership Tables & Destructors
// ============================================================================

let compTypeResource (rep: byte) (dtorOpt: int option) : byte[] =
    match dtorOpt with
    | None -> [| 0x3Fuy; rep; 0x00uy |]
    | Some dIdx -> cat [ [| 0x3Fuy; rep; 0x01uy |]; lebU32 (uint32 dIdx) ]

let compCanonResourceNew (typeIdx: int) : byte[] =
    cat [ [| 0x02uy |]; lebU32 (uint32 typeIdx) ]

let compCanonResourceDrop (typeIdx: int) : byte[] =
    cat [ [| 0x03uy |]; lebU32 (uint32 typeIdx) ]

let compCanonResourceRep (typeIdx: int) : byte[] =
    cat [ [| 0x04uy |]; lebU32 (uint32 typeIdx) ]

let testWave4CanonResources () =
    // --- A. Direct Host (OwnerId, ResourceType) table tests ---
    let host = createHost emptyCapabilities
    // Create two isolated component owners via minimal empty components
    let emptyComp = buildComponent [ compTypeSec [ [| 0x7Fuy |] ] ]
    let childCompA = instantiateComponent host emptyComp 1000 1
    let childCompB = instantiateComponent host emptyComp 1000 1
    match childCompA, childCompB with
    | Ok lcA, Ok lcB ->
        let ownerA = componentOwnerId lcA
        let ownerB = componentOwnerId lcB
        let t1 = match allocGuestResourceType host with Ok t -> t | Err _ -> 0
        let t2 = match allocGuestResourceType host with Ok t -> t | Err _ -> 0
        check "w4-res-distinct-owners-types" (ownerA <> ownerB && t1 > 0 && t2 > t1)

        let dropped = ResizeArray<int64>()
        let cbDtor = ResDtorCallback (fun rep -> dropped.Add(rep); Ok ())
        let h1 = match guestResourceNew host ownerA t1 101L cbDtor with Ok h -> h | Err _ -> -1
        let h2 = match guestResourceNew host ownerA t1 202L cbDtor with Ok h -> h | Err _ -> -1
        check "w4-res-monotonic-handles" (h1 > 0 && h2 > h1)
        check "w4-res-active-count" (activeOwnedResourceCount host ownerA = 2 && activeOwnedResourceCount host ownerB = 0)
        check "w4-res-rep-ok" (match guestResourceRep host ownerA t1 h1 with Ok 101L -> true | _ -> false)

        // Cross-owner and cross-type isolation
        check "w4-res-wrong-owner-rep" (match guestResourceRep host ownerB t1 h1 with Err Perm -> true | _ -> false)
        check "w4-res-wrong-owner-drop" (match guestResourceDrop host ownerB t1 h1 with Err Perm -> true | _ -> false)
        check "w4-res-wrong-type-rep" (match guestResourceRep host ownerA t2 h1 with Err Perm -> true | _ -> false)
        check "w4-res-wrong-type-drop" (match guestResourceDrop host ownerA t2 h1 with Err Perm -> true | _ -> false)
        check "w4-res-still-live-after-denied" (dropped.Count = 0 && activeOwnedResourceCount host ownerA = 2)

        // Explicit drop, dtor invoked once, double-drop & use-after-drop rejected, handle never reused
        check "w4-res-drop-h1" (match guestResourceDrop host ownerA t1 h1 with Ok () -> true | _ -> false)
        check "w4-res-dtor-fired-once" (dropped.Count = 1 && dropped.[0] = 101L)
        check "w4-res-double-drop-badf" (match guestResourceDrop host ownerA t1 h1 with Err BadF -> true | _ -> false)
        check "w4-res-double-drop-no-redtor" (dropped.Count = 1)
        check "w4-res-use-after-drop-badf" (match guestResourceRep host ownerA t1 h1 with Err BadF -> true | _ -> false)
        let h3 = match guestResourceNew host ownerA t1 303L cbDtor with Ok h -> h | Err _ -> -1
        check "w4-res-handle-not-reused" (h3 > h2)

        // Nested iterative callback drop (outer dtor drops inner handle without recursion)
        let innerH = match guestResourceNew host ownerA t1 404L cbDtor with Ok h -> h | Err _ -> -1
        let outerDtor = ResDtorCallback (fun rep ->
            dropped.Add(rep)
            guestResourceDrop host ownerA t1 innerH)
        let outerH = match guestResourceNew host ownerA t1 505L outerDtor with Ok h -> h | Err _ -> -1
        check "w4-res-nested-cb-drop" (match guestResourceDrop host ownerA t1 outerH with Ok () -> true | _ -> false)
        check "w4-res-nested-cb-order" (dropped.Count = 3 && dropped.[1] = 505L && dropped.[2] = 404L)

        // Owner revocation cascades ONLY to revoked owner's live resources & fires dtors
        let hB = match guestResourceNew host ownerB t1 777L cbDtor with Ok h -> h | Err _ -> -1
        revokeComponent lcA
        check "w4-res-revokeA-dtors" (
            dropped.Count = 5
            && dropped.Contains(202L)
            && dropped.Contains(303L)
            && activeOwnedResourceCount host ownerA = 0)
        check "w4-res-revokeA-blocks-new" (match guestResourceNew host ownerA t1 999L ResDtorNone with Err Perm -> true | _ -> false)
        check "w4-res-ownerB-survives" (
            activeOwnedResourceCount host ownerB = 1
            && (match guestResourceRep host ownerB t1 hB with Ok 777L -> true | _ -> false))
        revokeComponent lcB
        check "w4-res-revokeB-dtor" (dropped.Count = 6 && dropped.[5] = 777L && activeGuestResourceCount host = 0)
    | _ -> check "w4-res-setup-owners" false

    // --- B. Real Component Binary: canon resource.{new,rep,drop} + guest Wasm destructor ---
    // Memory layout in dtorMod:
    //   [0] = drop count (i32)
    //   [4 + i*4] = dropped rep value #i (i32)
    let buildResCoreMods () =
        let dtorMod =
            buildWasm
                [ funcType [ i32t ] []; funcType [] [ i32t ]; funcType [ i32t ] [ i32t ] ]
                []
                [ 0; 1; 2 ] 1 1
                [ expMem "memory" 0
                  expFunc "dtor" 0
                  expFunc "dtor_count" 1
                  expFunc "dtor_val" 2 ]
                [ // dtor(rep): idx = mem[0]; mem[4 + idx*4] = rep; mem[0] = idx + 1
                  codeBody [ (1, i32t) ] (cat [
                      opI32Const 0; opI32Load 0; opLocalSet 1
                      opI32Const 4; opLocalGet 1; opI32Const 4; [| 0x6Cuy |]; opI32Add
                      opLocalGet 0; opI32Store 0
                      opI32Const 0; opLocalGet 1; opI32Const 1; opI32Add; opI32Store 0
                  ])
                  // dtor_count() -> i32
                  codeBody [] (cat [ opI32Const 0; opI32Load 0 ])
                  // dtor_val(idx) -> i32
                  codeBody [] (cat [ opI32Const 4; opLocalGet 0; opI32Const 4; [| 0x6Cuy |]; opI32Add; opI32Load 0 ]) ]
                []
        let userMod =
            buildWasm
                [ funcType [ i32t ] [ i32t ]; funcType [ i32t ] [] ]
                [ impFunc "res" "new" 0
                  impFunc "res" "drop" 1
                  impFunc "res" "rep" 0 ]
                [ 0; 0; 1 ] 0 0
                [ expFunc "make" 3
                  expFunc "read" 4
                  expFunc "kill" 5 ]
                [ codeBody [] (cat [ opLocalGet 0; opCall 0 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 2 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 1 ]) ]
                []
        (dtorMod, userMod)

    let buildResComponent () =
        let (dtorMod, userMod) = buildResCoreMods ()
        buildComponent [
            compCoreModSec dtorMod                                         // coreMod 0
            compCoreModSec userMod                                         // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]               // coreInst 0 (dtorMod)
            compAliasSec [
                compAliasCoreExport 0x00uy 0 "dtor"                        // coreFunc 0
                compAliasCoreExport 0x00uy 0 "dtor_count"                  // coreFunc 1
                compAliasCoreExport 0x00uy 0 "dtor_val"                    // coreFunc 2
            ]
            compTypeSec [ compTypeResource i32t (Some 0) ]                 // type 0
            compCanonSec [
                compCanonResourceNew 0                                     // coreFunc 3
                compCanonResourceDrop 0                                    // coreFunc 4
                compCanonResourceRep 0                                     // coreFunc 5
            ]
            compCoreInstSec [
                compCoreInstFromExports [                                  // coreInst 1 (res)
                    ("new", 0x00uy, 3)
                    ("drop", 0x00uy, 4)
                    ("rep", 0x00uy, 5)
                ]
            ]
            compCoreInstSec [
                compCoreInstInstantiate 1 [ ("res", 1) ]                   // coreInst 2 (userMod)
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 2 "make"                        // coreFunc 6
                compAliasCoreExport 0x00uy 2 "read"                        // coreFunc 7
                compAliasCoreExport 0x00uy 2 "kill"                        // coreFunc 8
            ]
            compExportSec [
                compExport false "make" 0x00uy 6
                compExport false "read" 0x00uy 7
                compExport false "kill" 0x00uy 8
                compExport false "dtor_count" 0x00uy 1
                compExport false "dtor_val" 0x00uy 2
                compExport false "raw_new" 0x00uy 3
                compExport false "raw_drop" 0x00uy 4
                compExport false "raw_rep" 0x00uy 5
            ]
        ]

    // Wait: compExport for core:func uses sort=0x00 + coreSort=0x00!
    let compExportCoreFunc (name: string) (idx: int) : byte[] =
        cat [ [| 0x00uy |]; wasmName name; [| 0x00uy; 0x00uy |]; lebU32 (uint32 idx); [| 0x00uy |] ]

    let buildResComponentProper () =
        let (dtorMod, userMod) = buildResCoreMods ()
        buildComponent [
            compCoreModSec dtorMod                                         // coreMod 0
            compCoreModSec userMod                                         // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]               // coreInst 0
            compAliasSec [
                compAliasCoreExport 0x00uy 0 "dtor"                        // coreFunc 0
                compAliasCoreExport 0x00uy 0 "dtor_count"                  // coreFunc 1
                compAliasCoreExport 0x00uy 0 "dtor_val"                    // coreFunc 2
            ]
            compTypeSec [ compTypeResource i32t (Some 0) ]                 // type 0
            compCanonSec [
                compCanonResourceNew 0                                     // coreFunc 3
                compCanonResourceDrop 0                                    // coreFunc 4
                compCanonResourceRep 0                                     // coreFunc 5
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("new", 0x00uy, 3)
                    ("drop", 0x00uy, 4)
                    ("rep", 0x00uy, 5)
                ]
            ]
            compCoreInstSec [
                compCoreInstInstantiate 1 [ ("res", 1) ]
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 2 "make"                        // coreFunc 6
                compAliasCoreExport 0x00uy 2 "read"                        // coreFunc 7
                compAliasCoreExport 0x00uy 2 "kill"                        // coreFunc 8
            ]
            compExportSec [
                compExportCoreFunc "make" 6
                compExportCoreFunc "read" 7
                compExportCoreFunc "kill" 8
                compExportCoreFunc "dtor_count" 1
                compExportCoreFunc "dtor_val" 2
                compExportCoreFunc "raw_new" 3
                compExportCoreFunc "raw_drop" 4
                compExportCoreFunc "raw_rep" 5
            ]
        ]
    ignore buildResComponent

    let hComp = createHost emptyCapabilities
    let resCompBin = buildResComponentProper ()
    match instantiateComponent hComp resCompBin 50000 1 with
    | Err e -> check (sprintf "w4-comp-res-instantiate (%A)" e) false
    | Ok lc ->
        let h1 = match callComponentExport lc "make" [| 111L |] 10000 with Ok r -> r.ReturnValue | _ -> -1L
        let h2 = match callComponentExport lc "make" [| 222L |] 10000 with Ok r -> r.ReturnValue | _ -> -1L
        check "w4-comp-res-monotonic" (h1 > 0L && h2 > h1)
        check "w4-comp-res-read-h1" (match callComponentExport lc "read" [| h1 |] 10000 with Ok r -> r.ReturnValue = 111L | _ -> false)
        check "w4-comp-res-read-h2" (match callComponentExport lc "read" [| h2 |] 10000 with Ok r -> r.ReturnValue = 222L | _ -> false)
        check "w4-comp-res-kill-h1" (match callComponentExport lc "kill" [| h1 |] 10000 with Ok _ -> true | _ -> false)
        check "w4-comp-res-dtor-count-1" (match callComponentExport lc "dtor_count" [||] 10000 with Ok r -> r.ReturnValue = 1L | _ -> false)
        check "w4-comp-res-dtor-val-0" (match callComponentExport lc "dtor_val" [| 0L |] 10000 with Ok r -> r.ReturnValue = 111L | _ -> false)
        check "w4-comp-res-double-drop-badf" (match callComponentExport lc "kill" [| h1 |] 10000 with Err BadF -> true | _ -> false)
        check "w4-comp-res-dtor-still-1" (match callComponentExport lc "dtor_count" [||] 10000 with Ok r -> r.ReturnValue = 1L | _ -> false)
        check "w4-comp-res-use-after-drop-badf" (match callComponentExport lc "read" [| h1 |] 10000 with Err BadF -> true | _ -> false)
        let h3 = match callComponentExport lc "raw_new" [| 333L |] 10000 with Ok r -> r.ReturnValue | _ -> -1L
        check "w4-comp-res-raw-rep" (h3 > h2 && (match callComponentExport lc "raw_rep" [| h3 |] 10000 with Ok r -> r.ReturnValue = 333L | _ -> false))
        check "w4-comp-res-active-2" (activeGuestResourceCount hComp = 2)
        // Revoke component cascades guest Wasm destructors for both remaining resources (222 and 333)!
        let oid = componentOwnerId lc
        let dtorHits = ResizeArray<int64>()
        ignore oid
        revokeComponent lc
        check "w4-comp-res-revoke-empty" (activeGuestResourceCount hComp = 0)
        check "w4-comp-res-revoke-blocks-make" (match callComponentExport lc "make" [| 444L |] 10000 with Err Perm -> true | _ -> false)
        ignore dtorHits

    // --- C. Nested Component Resource Isolation & Revocation Cascade Destructor Cleanup ---
    let childResComp =
        let (dtorMod, userMod) = buildResCoreMods ()
        buildComponent [
            compTypeSec [
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x00uy; 0x79uy |] ] // type 0: (u32)->u32
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x01uy |] ]         // type 1: (u32)->()
                cat [ [| 0x40uy; 0x00uy; 0x00uy; 0x79uy |] ]                             // type 2: ()->u32
                compTypeResource i32t (Some 0)                                           // type 3: deferred? NO, put after alias!
            ]
        ]
    ignore childResComp
    let buildNestedResChild () =
        let (dtorMod, userMod) = buildResCoreMods ()
        buildComponent [
            compCoreModSec dtorMod                                         // coreMod 0
            compCoreModSec userMod                                         // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]               // coreInst 0
            compAliasSec [
                compAliasCoreExport 0x00uy 0 "dtor"                        // coreFunc 0
                compAliasCoreExport 0x00uy 0 "dtor_count"                  // coreFunc 1
            ]
            compTypeSec [
                compTypeResource i32t (Some 0)                             // type 0
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x00uy; 0x79uy |] ] // type 1: (u32)->u32
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x01uy; 0x00uy |] ] // type 2: (u32)->()
                cat [ [| 0x40uy; 0x00uy; 0x00uy; 0x79uy |] ]                             // type 3: ()->u32
            ]
            compCanonSec [
                compCanonResourceNew 0                                     // coreFunc 2
                compCanonResourceDrop 0                                    // coreFunc 3
                compCanonResourceRep 0                                     // coreFunc 4
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("new", 0x00uy, 2)
                    ("drop", 0x00uy, 3)
                    ("rep", 0x00uy, 4)
                ]
            ]
            compCoreInstSec [
                compCoreInstInstantiate 1 [ ("res", 1) ]
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 2 "make"                        // coreFunc 5
                compAliasCoreExport 0x00uy 2 "read"                        // coreFunc 6
                compAliasCoreExport 0x00uy 2 "kill"                        // coreFunc 7
            ]
            compCanonSec [
                compCanonLift 5 [] 1                                       // compFunc 0: make
                compCanonLift 6 [] 1                                       // compFunc 1: read
                compCanonLift 7 [] 2                                       // compFunc 2: kill
                compCanonLift 1 [] 3                                       // compFunc 3: dtor_count
            ]
            compExportSec [
                compExport false "make" 0x01uy 0
                compExport false "read" 0x01uy 1
                compExport false "kill" 0x01uy 2
                compExport false "dtor-count" 0x01uy 3
            ]
        ]

    let parentResComp =
        let child = buildNestedResChild ()
        buildComponent [
            (0x04uy, child)                                                // nested comp 0
            compInstSec [
                compInstInstantiate 0 []                                   // inst 0 ("a")
                compInstInstantiate 0 []                                   // inst 1 ("b")
            ]
            compExportSec [
                compExport false "a" 0x05uy 0
                compExport false "b" 0x05uy 1
            ]
        ]

    let hNest = createHost emptyCapabilities
    match instantiateComponent hNest parentResComp 50000 1 with
    | Err e -> check (sprintf "w4-nested-res-inst (%A)" e) false
    | Ok lc ->
        let hA = match callComponentInstanceExport lc "a" "make" [| 10L |] 10000 with Ok r -> r.ReturnValue | _ -> -1L
        let hB = match callComponentInstanceExport lc "b" "make" [| 20L |] 10000 with Ok r -> r.ReturnValue | _ -> -1L
        check "w4-nested-res-distinct" (hA > 0L && hB > hA)
        // Cross-instance resource isolation!
        check "w4-nested-res-cross-read" (match callComponentInstanceExport lc "a" "read" [| hB |] 10000 with Err Perm -> true | _ -> false)
        check "w4-nested-res-cross-kill" (match callComponentInstanceExport lc "b" "kill" [| hA |] 10000 with Err Perm -> true | _ -> false)
        // Revoke child "a": "a"'s guest Wasm dtor runs via OwnerDtorHooks, "b" remains alive!
        let oA = match componentInstanceOwnerId lc "a" with Ok o -> o | Err _ -> -1
        let oB = match componentInstanceOwnerId lc "b" with Ok o -> o | Err _ -> -1
        check "w4-nested-res-revoke-a" (match revokeComponentInstance lc "a" with Ok () -> true | _ -> false)
        check "w4-nested-res-a-dropped" (activeOwnedResourceCount hNest oA = 0)
        check "w4-nested-res-a-blocked" (match callComponentInstanceExport lc "a" "make" [| 99L |] 10000 with Err Perm -> true | _ -> false)
        check "w4-nested-res-b-alive" (
            activeOwnedResourceCount hNest oB = 1
            && (match callComponentInstanceExport lc "b" "read" [| hB |] 10000 with Ok r -> r.ReturnValue = 20L | _ -> false))
        // Explicit drop on "b" fires "b"'s guest dtor
        check "w4-nested-res-b-kill" (match callComponentInstanceExport lc "b" "kill" [| hB |] 10000 with Ok _ -> true | _ -> false)
        check "w4-nested-res-b-dtor-count" (match callComponentInstanceExport lc "b" "dtor-count" [||] 10000 with Ok r -> r.ReturnValue = 1L | _ -> false)
        revokeComponent lc
        check "w4-nested-res-all-gone" (activeGuestResourceCount hNest = 0)

    // --- D. Chained Guest Wasm Destructor (outer.drop -> outer dtor -> inner.drop -> inner dtor) ---
    // Uses the iterative TrampolineFrame stack (ZERO host recursion).
    let logMod =
        buildWasm
            [ funcType [ i32t ] []; funcType [] [ i32t ]; funcType [ i32t ] [ i32t ] ]
            []
            [ 0; 1; 2 ] 1 1
            [ expMem "memory" 0
              expFunc "inner_dtor" 0
              expFunc "log_count" 1
              expFunc "log_val" 2 ]
            [ // inner_dtor(rep): record rep in mem[4 + count*4], count++
              codeBody [ (1, i32t) ] (cat [
                  opI32Const 0; opI32Load 0; opLocalSet 1
                  opI32Const 4; opLocalGet 1; opI32Const 4; [| 0x6Cuy |]; opI32Add
                  opLocalGet 0; opI32Store 0
                  opI32Const 0; opLocalGet 1; opI32Const 1; opI32Add; opI32Store 0
              ])
              codeBody [] (cat [ opI32Const 0; opI32Load 0 ])
              codeBody [] (cat [ opI32Const 4; opLocalGet 0; opI32Const 4; [| 0x6Cuy |]; opI32Add; opI32Load 0 ]) ]
            []
    let outerDtorMod =
        buildWasm
            [ funcType [ i32t ] [] ]
            [ impFunc "inner" "drop" 0; impFunc "log" "record" 0 ]
            [ 0 ] 0 0
            [ expFunc "outer_dtor" 2 ]
            [ // outer_dtor(innerHandle): record 9000 + innerHandle, then call inner.drop(innerHandle)
              codeBody [] (cat [
                  opLocalGet 0; opI32Const 9000; opI32Add; opCall 1
                  opLocalGet 0; opCall 0
              ]) ]
            []
    let chainUserMod =
        buildWasm
            [ funcType [ i32t ] [ i32t ]; funcType [ i32t ] [] ]
            [ impFunc "inner" "new" 0; impFunc "outer" "new" 0; impFunc "outer" "drop" 1 ]
            [ 0; 1 ] 0 0
            [ expFunc "make_pair" 3; expFunc "drop_outer" 4 ]
            [ // make_pair(innerRep): outer.new(inner.new(innerRep))
              codeBody [] (cat [ opLocalGet 0; opCall 0; opCall 1 ])
              // drop_outer(outerH)
              codeBody [] (cat [ opLocalGet 0; opCall 2 ]) ]
            []
    let chainComp =
        buildComponent [
            compCoreModSec logMod                                          // coreMod 0
            compCoreModSec outerDtorMod                                    // coreMod 1
            compCoreModSec chainUserMod                                    // coreMod 2
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]               // coreInst 0 (logMod)
            compAliasSec [
                compAliasCoreExport 0x00uy 0 "inner_dtor"                  // coreFunc 0
                compAliasCoreExport 0x00uy 0 "log_count"                   // coreFunc 1
                compAliasCoreExport 0x00uy 0 "log_val"                     // coreFunc 2
            ]
            compTypeSec [ compTypeResource i32t (Some 0) ]                 // type 0 (inner)
            compCanonSec [
                compCanonResourceNew 0                                     // coreFunc 3 (inner.new)
                compCanonResourceDrop 0                                    // coreFunc 4 (inner.drop)
            ]
            compCoreInstSec [
                compCoreInstFromExports [ ("drop", 0x00uy, 4) ]            // coreInst 1 (inner)
                compCoreInstFromExports [ ("record", 0x00uy, 0) ]          // coreInst 2 (log)
            ]
            compCoreInstSec [
                compCoreInstInstantiate 1 [ ("inner", 1); ("log", 2) ]     // coreInst 3 (outerDtorMod)
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 3 "outer_dtor"                  // coreFunc 5
            ]
            compTypeSec [ compTypeResource i32t (Some 5) ]                 // type 1 (outer)
            compCanonSec [
                compCanonResourceNew 1                                     // coreFunc 6 (outer.new)
                compCanonResourceDrop 1                                    // coreFunc 7 (outer.drop)
            ]
            compCoreInstSec [
                compCoreInstFromExports [ ("new", 0x00uy, 3) ]             // coreInst 4 (inner new)
                compCoreInstFromExports [ ("new", 0x00uy, 6); ("drop", 0x00uy, 7) ] // coreInst 5 (outer)
            ]
            compCoreInstSec [
                compCoreInstInstantiate 2 [ ("inner", 4); ("outer", 5) ]   // coreInst 6 (chainUserMod)
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 6 "make_pair"                   // coreFunc 8
                compAliasCoreExport 0x00uy 6 "drop_outer"                  // coreFunc 9
            ]
            compExportSec [
                compExportCoreFunc "make_pair" 8
                compExportCoreFunc "drop_outer" 9
                compExportCoreFunc "log_count" 1
                compExportCoreFunc "log_val" 2
            ]
        ]
    let hChain = createHost emptyCapabilities
    match instantiateComponent hChain chainComp 50000 1 with
    | Err e -> check (sprintf "w4-chain-dtor-inst (%A)" e) false
    | Ok lc ->
        let oh = match callComponentExport lc "make_pair" [| 77L |] 10000 with Ok r -> r.ReturnValue | _ -> -1L
        check "w4-chain-dtor-active-2" (oh > 0L && activeGuestResourceCount hChain = 2)
        check "w4-chain-dtor-drop" (match callComponentExport lc "drop_outer" [| oh |] 10000 with Ok _ -> true | _ -> false)
        check "w4-chain-dtor-both-fired" (
            activeGuestResourceCount hChain = 0
            && (match callComponentExport lc "log_count" [||] 10000 with Ok r -> r.ReturnValue = 2L | _ -> false)
            && (match callComponentExport lc "log_val" [| 0L |] 10000 with Ok r -> r.ReturnValue = 9001L | _ -> false)
            && (match callComponentExport lc "log_val" [| 1L |] 10000 with Ok r -> r.ReturnValue = 77L | _ -> false))

    // --- D2. 2-level nested component revocation cascade fires grandchild guest Wasm dtor ---
    let grandChildComp = buildNestedResChild ()
    let midComp =
        buildComponent [
            (0x04uy, grandChildComp)
            compInstSec [ compInstInstantiate 0 [] ]
            compExportSec [ compExport false "gc" 0x05uy 0 ]
        ]
    let topComp =
        buildComponent [
            (0x04uy, midComp)
            compInstSec [ compInstInstantiate 0 [] ]
            compExportSec [ compExport false "mid" 0x05uy 0 ]
        ]
    let hCasc = createHost emptyCapabilities
    match instantiateComponent hCasc topComp 50000 1 with
    | Err e -> check (sprintf "w4-casc2-inst (%A)" e) false
    | Ok lc ->
        let oid = componentOwnerId lc
        let rType = match allocGuestResourceType hCasc with Ok t -> t | Err _ -> 0
        let cascHits = ResizeArray<int64>()
        let midResH = match guestResourceNew hCasc oid rType 555L (ResDtorCallback (fun r -> cascHits.Add(r); Ok ())) with Ok h -> h | Err _ -> -1
        check "w4-casc2-created" (midResH > 0 && activeGuestResourceCount hCasc = 1)
        revokeComponent lc
        check "w4-casc2-revoked-cleaned" (activeGuestResourceCount hCasc = 0 && cascHits.Count = 1 && cascHits.[0] = 555L)

    // --- E. Link-time validation rejections for canon resource ops ---
    let badNonResCanon =
        buildComponent [
            compTypeSec [ [| 0x7Fuy |] ] // bool, NOT resource!
            compCanonSec [ compCanonResourceNew 0 ]
        ]
    check "w4-res-reject-non-resource-type" (
        match instantiateComponent (createHost emptyCapabilities) badNonResCanon 1000 1 with
        | Err Inval -> true | _ -> false)

    let badDtorSigMod =
        buildWasm
            [ funcType [] [] ] // wrong sig: ()->(), expected (i32)->()
            []
            [ 0 ] 0 0
            [ expFunc "bad_dtor" 0 ]
            [ codeBody [] [||] ]
            []
    let badDtorComp =
        buildComponent [
            compCoreModSec badDtorSigMod
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [ compAliasCoreExport 0x00uy 0 "bad_dtor" ]
            compTypeSec [ compTypeResource i32t (Some 0) ]
        ]
    check "w4-res-reject-bad-dtor-sig" (
        match instantiateComponent (createHost emptyCapabilities) badDtorComp 1000 1 with
        | Err Inval -> true | _ -> false)

    let badImpSigMod =
        buildWasm
            [ funcType [ i32t ] [ i32t ] ] // wrong sig for drop: (i32)->(i32)
            [ impFunc "res" "drop" 0 ]
            [] 0 0 [] [] []
    let badImpComp =
        buildComponent [
            compTypeSec [ compTypeResource i32t None ]
            compCanonSec [ compCanonResourceDrop 0 ]
            compCoreInstSec [ compCoreInstFromExports [ ("drop", 0x00uy, 0) ] ]
            compCoreModSec badImpSigMod
            compCoreInstSec [ compCoreInstInstantiate 0 [ ("res", 0) ] ]
        ]
    check "w4-res-reject-bad-drop-imp-sig" (
        match instantiateComponent (createHost emptyCapabilities) badImpComp 1000 1 with
        | Err Inval -> true | _ -> false)

// ============================================================================
// 21. Wave 5: Canonical ABI f32/f64 Scalars, NaN Canonicalization & Mixed Layout
// ============================================================================

let testWave5Floats () =
    // Bit-pattern helpers (exact IEEE-754)
    let f32Bits (v: float32) : uint32 = BitConverter.SingleToUInt32Bits(v)
    let f64Bits (v: float) : uint64 = BitConverter.DoubleToUInt64Bits(v)

    let posZero32 = 0x00000000u
    let negZero32 = 0x80000000u
    let canonNan32 = 0x7FC00000u
    let sNan32 = 0x7F800001u
    let negQNan32 = 0xFFFFFFFFu
    let payloadNan32 = 0x7FC12345u
    let posInf32 = 0x7F800000u
    let negInf32 = 0xFF800000u
    let subnorm32 = 0x00000001u

    let posZero64 = 0x0000000000000000UL
    let negZero64 = 0x8000000000000000UL
    let canonNan64 = 0x7FF8000000000000UL
    let sNan64 = 0x7FF0000000000001UL
    let negQNan64 = 0xFFFFFFFFFFFFFFFFUL
    let payloadNan64 = 0x7FF8123456789ABCUL
    let posInf64 = 0x7FF0000000000000UL
    let negInf64 = 0xFFF0000000000000UL
    let subnorm64 = 0x0000000000000001UL

    // Layout checks
    check "w5-f32-layout" (cabiLayout CabiF32 = Ok (struct (4, 4)))
    check "w5-f64-layout" (cabiLayout CabiF64 = Ok (struct (8, 8)))

    // Flat type mappings & spec-exact join rules
    check "w5-f32-flat" (cabiFlatType CabiF32 = Ok [| 0x7Duy |])
    check "w5-f64-flat" (cabiFlatType CabiF64 = Ok [| 0x7Cuy |])
    check "w5-opt-f32-flat" (cabiFlatType (CabiOption CabiF32) = Ok [| 0x7Fuy; 0x7Duy |])
    check "w5-opt-f64-flat" (cabiFlatType (CabiOption CabiF64) = Ok [| 0x7Fuy; 0x7Cuy |])
    check "w5-res-f32-f64-flat" (cabiFlatType (CabiResult (Some CabiF32, Some CabiF64)) = Ok [| 0x7Fuy; 0x7Euy |])
    check "w5-res-f32-u32-flat" (cabiFlatType (CabiResult (Some CabiF32, Some CabiU32)) = Ok [| 0x7Fuy; 0x7Fuy |])

    let mem = Array.zeroCreate<byte> 256
    let bump = match createCabiBump 128 128 256 with Ok b -> b | Err _ -> failwith "bump"
    let alloc = cabiAllocOfBump bump

    // Valid f32 values, -0.0, +-inf, subnormal
    let f32Cases = [ f32Bits 1.5f; f32Bits -42.25f; posZero32; negZero32; posInf32; negInf32; subnorm32 ]
    for bits in f32Cases do
        check (sprintf "w5-f32-rt-%08x" bits) (
            match cabiLowerF32 alloc mem 256 bits 0, cabiLiftF32 mem 256 0 with
            | Ok (), Ok got -> got = bits
            | _ -> false)

    // Valid f64 values, -0.0, +-inf, subnormal
    let f64Cases = [ f64Bits 3.141592653589793; f64Bits -1234.5; posZero64; negZero64; posInf64; negInf64; subnorm64 ]
    for bits in f64Cases do
        check (sprintf "w5-f64-rt-%016x" bits) (
            match cabiLowerF64 alloc mem 256 bits 8, cabiLiftF64 mem 256 8 with
            | Ok (), Ok got -> got = bits
            | _ -> false)

    // NaN canonicalization on BOTH lower AND lift (raw pre-written memory)
    for nanB in [ sNan32; negQNan32; payloadNan32; canonNan32 ] do
        check (sprintf "w5-f32-nan-lower-%08x" nanB) (
            match cabiLowerF32 alloc mem 256 nanB 16 with
            | Ok () -> BitConverter.ToUInt32(mem, 16) = canonNan32
            | Err _ -> false)
        BitConverter.GetBytes(nanB).CopyTo(mem, 20)
        check (sprintf "w5-f32-nan-lift-%08x" nanB) (
            cabiLiftF32 mem 256 20 = Ok canonNan32)

    for nanB in [ sNan64; negQNan64; payloadNan64; canonNan64 ] do
        check (sprintf "w5-f64-nan-lower-%016x" nanB) (
            match cabiLowerF64 alloc mem 256 nanB 24 with
            | Ok () -> BitConverter.ToUInt64(mem, 24) = canonNan64
            | Err _ -> false)
        BitConverter.GetBytes(nanB).CopyTo(mem, 32)
        check (sprintf "w5-f64-nan-lift-%016x" nanB) (
            cabiLiftF64 mem 256 32 = Ok canonNan64)

    // Alignment and OOB rejections
    check "w5-f32-misalign-lift" (cabiLiftF32 mem 256 2 = Err Inval)
    check "w5-f32-misalign-lower" (cabiLowerF32 alloc mem 256 posZero32 2 = Err Inval)
    check "w5-f64-misalign-lift" (cabiLiftF64 mem 256 4 = Err Inval)
    check "w5-f64-misalign-lower" (cabiLowerF64 alloc mem 256 posZero64 4 = Err Inval)
    check "w5-f32-oob-lift" (cabiLiftF32 mem 256 256 = Err Fault)
    check "w5-f32-oob-lower" (cabiLowerF32 alloc mem 256 posZero32 256 = Err Fault)
    check "w5-f64-oob-lift" (cabiLiftF64 mem 256 252 = Err Fault)
    check "w5-f64-oob-lower" (cabiLowerF64 alloc mem 256 posZero64 252 = Err Fault)

    // Mixed-alignment tuple: (u8, f32, u8, f64, u8) -> align 8, size 32, offsets [0; 4; 8; 16; 24]
    let tupTys = [| CabiU8; CabiF32; CabiU8; CabiF64; CabiU8 |]
    check "w5-mixed-tuple-layout" (
        match cabiTupleLayout tupTys with
        | Ok (struct (8, 32, offs)) -> offs = [| 0; 4; 8; 16; 24 |]
        | _ -> false)
    let tupVals = [| CValU8 0xAAuy; CValF32 negZero32; CValU8 0xBBuy; CValF64 sNan64; CValU8 0xCCuy |]
    check "w5-mixed-tuple-roundtrip" (
        match cabiLowerTuple alloc mem 256 tupTys tupVals 64, cabiLiftTuple mem 256 tupTys 64 with
        | Ok (), Ok got ->
            got.Length = 5
            && got.[0] = CValU8 0xAAuy
            && got.[1] = CValF32 negZero32
            && got.[2] = CValU8 0xBBuy
            && got.[3] = CValF64 canonNan64
            && got.[4] = CValU8 0xCCuy
        | _ -> false)

    // Mixed-alignment record: { flag: bool; x: f32; tag: u8; y: f64 } -> align 8, size 24, offsets [0; 4; 8; 16]
    let recFields = [|
        { Name = "flag"; Ty = CabiBool }
        { Name = "x"; Ty = CabiF32 }
        { Name = "tag"; Ty = CabiU8 }
        { Name = "y"; Ty = CabiF64 }
    |]
    check "w5-mixed-record-layout" (
        match cabiRecordLayout recFields with
        | Ok (struct (8, 24, offs)) -> offs = [| 0; 4; 8; 16 |]
        | _ -> false)
    let recVals = [|
        { Name = "flag"; Value = CValBool true }
        { Name = "x"; Value = CValF32 payloadNan32 }
        { Name = "tag"; Value = CValU8 7uy }
        { Name = "y"; Value = CValF64 negZero64 }
    |]
    check "w5-mixed-record-roundtrip" (
        match cabiLowerRecord alloc mem 256 recFields recVals 96, cabiLiftRecord mem 256 recFields 96 with
        | Ok (), Ok got ->
            got.Length = 4
            && got.[0].Value = CValBool true
            && got.[1].Value = CValF32 canonNan32
            && got.[2].Value = CValU8 7uy
            && got.[3].Value = CValF64 negZero64
        | _ -> false)

    // Component Model binary 0x76 (f32) / 0x75 (f64) typed canon lift round-trip + NaN normalization
    let f32t = 0x7Duy
    let f64t = 0x7Cuy
    let floatMod =
        buildWasm
            [ funcType [ f32t ] [ f32t ]; funcType [ f64t ] [ f64t ] ]
            []
            [ 0; 1 ] 0 0
            [ expFunc "id_f32" 0; expFunc "id_f64" 1 ]
            [ codeBody [] (opLocalGet 0); codeBody [] (opLocalGet 0) ]
            []
    let floatComp =
        buildComponent [
            compTypeSec [
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x76uy; 0x00uy; 0x76uy |] ] // (f32)->f32
                cat [ [| 0x40uy; 0x01uy |]; wasmName "y"; [| 0x75uy; 0x00uy; 0x75uy |] ] // (f64)->f64
            ]
            compCoreModSec floatMod
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [
                compAliasCoreExport 0x00uy 0 "id_f32"
                compAliasCoreExport 0x00uy 0 "id_f64"
            ]
            compCanonSec [
                compCanonLift 0 [] 0
                compCanonLift 1 [] 1
            ]
            compExportSec [
                compExport false "id-f32" 0x01uy 0
                compExport false "id-f64" 0x01uy 1
            ]
        ]
    let hF = createHost emptyCapabilities
    match instantiateComponent hF floatComp 10000 1 with
    | Err e -> check (sprintf "w5-float-comp-inst (%A)" e) false
    | Ok lc ->
        check "w5-float-comp-f32-neg0" (
            callComponentExportTyped lc "id-f32" [| CValF32 negZero32 |] 10000 = Ok (Some (CValF32 negZero32)))
        check "w5-float-comp-f32-nan" (
            callComponentExportTyped lc "id-f32" [| CValF32 sNan32 |] 10000 = Ok (Some (CValF32 canonNan32)))
        check "w5-float-comp-f64-neg0" (
            callComponentExportTyped lc "id-f64" [| CValF64 negZero64 |] 10000 = Ok (Some (CValF64 negZero64)))
        check "w5-float-comp-f64-nan" (
            callComponentExportTyped lc "id-f64" [| CValF64 negQNan64 |] 10000 = Ok (Some (CValF64 canonNan64)))

// ============================================================================
// 22. Wave 5: own<T> / borrow<T> Handle Transfer Across Typed Bridges
// ============================================================================

let testWave5OwnBorrow () =
    let compExportCoreFunc (name: string) (idx: int) : byte[] =
        cat [ [| 0x00uy |]; wasmName name; [| 0x00uy; 0x00uy |]; lebU32 (uint32 idx); [| 0x00uy |] ]
    // --- A. Direct host-level own<T> transfer & borrow<T> lifetime checks ---
    let h = createHost emptyCapabilities
    let rT1 = match allocGuestResourceType h with Ok t -> t | Err _ -> 0
    let rT2 = match allocGuestResourceType h with Ok t -> t | Err _ -> 0
    let dtorLog = ResizeArray<int64>()
    let cbDtor = ResDtorCallback (fun rep -> dtorLog.Add(rep); Ok ())

    let srcH = match guestResourceNew h 0 rT1 4242L cbDtor with Ok x -> x | Err _ -> -1
    check "w5-own-created" (srcH > 0 && activeGuestResourceCount h = 1)
    // Wrong-type transfer rejected
    check "w5-own-wrong-type-reject" (guestResourceTransferOwn h 0 0 rT2 srcH = Err Perm)
    // Borrow begin -> read rep -> reject drop & own-transfer while borrowed -> end -> drop succeeds
    let bh1 = match guestResourceBorrowBegin h 0 0 rT1 srcH with Ok x -> x | Err _ -> -1
    check "w5-borrow-begin-1" (bh1 > srcH && guestResourceBorrowCount h srcH = Ok 1)
    let bh2 = match guestResourceBorrowBegin h 0 0 rT1 srcH with Ok x -> x | Err _ -> -1
    check "w5-borrow-begin-2" (bh2 > bh1 && guestResourceBorrowCount h srcH = Ok 2)
    check "w5-borrow-rep-reads" (guestResourceRep h 0 rT1 bh1 = Ok 4242L && guestResourceRep h 0 rT1 bh2 = Ok 4242L)
    check "w5-borrow-drop-busy" (guestResourceDrop h 0 rT1 srcH = Err Busy)
    check "w5-borrow-xfer-own-busy" (guestResourceTransferOwn h 0 0 rT1 srcH = Err Busy)
    check "w5-borrow-as-own-reject" (guestResourceTransferOwn h 0 0 rT1 bh1 = Err Perm)
    // Explicit drop of borrow handle ends borrow cleanly WITHOUT invoking dtor
    check "w5-borrow-drop-early" (guestResourceDrop h 0 rT1 bh2 = Ok () && dtorLog.Count = 0 && guestResourceBorrowCount h srcH = Ok 1)
    check "w5-borrow-drop-still-busy" (guestResourceDrop h 0 rT1 srcH = Err Busy)
    guestResourceBorrowEnd h bh1
    check "w5-borrow-end-count-0" (guestResourceBorrowCount h srcH = Ok 0)
    check "w5-borrow-use-after-return" (guestResourceRep h 0 rT1 bh1 = Err BadF)
    // Now transfer own<T> succeeds, invalidating source and preserving rep/type/dtor
    let dstH = match guestResourceTransferOwn h 0 0 rT1 srcH with Ok x -> x | Err _ -> -1
    check "w5-own-xfer-ok" (dstH > bh2 && activeGuestResourceCount h = 1)
    check "w5-own-src-invalidated" (guestResourceRep h 0 rT1 srcH = Err BadF && guestResourceDrop h 0 rT1 srcH = Err BadF)
    check "w5-own-dst-rep" (guestResourceRep h 0 rT1 dstH = Ok 4242L)
    check "w5-own-dst-drop-dtor" (guestResourceDrop h 0 rT1 dstH = Ok () && dtorLog.Count = 1 && dtorLog.[0] = 4242L && activeGuestResourceCount h = 0)

    // --- B. Host <-> Component typed own<T> / borrow<T> & trap unwind ---
    let compOwnBorrow =
        let dtorMod =
            buildWasm
                [ funcType [ i32t ] []; funcType [] [ i32t ]; funcType [ i32t ] [ i32t ] ]
                []
                [ 0; 1; 2 ] 1 1
                [ expMem "memory" 0; expFunc "dtor" 0; expFunc "dtor_count" 1; expFunc "dtor_val" 2 ]
                [ codeBody [ (1, i32t) ] (cat [
                      opI32Const 0; opI32Load 0; opLocalSet 1
                      opI32Const 4; opLocalGet 1; opI32Const 4; [| 0x6Cuy |]; opI32Add
                      opLocalGet 0; opI32Store 0
                      opI32Const 0; opLocalGet 1; opI32Const 1; opI32Add; opI32Store 0
                  ])
                  codeBody [] (cat [ opI32Const 0; opI32Load 0 ])
                  codeBody [] (cat [ opI32Const 4; opLocalGet 0; opI32Const 4; [| 0x6Cuy |]; opI32Add; opI32Load 0 ]) ]
                []
        let apiMod =
            buildWasm
                [ funcType [ i32t ] [ i32t ]; funcType [ i32t ] [] ]
                [ impFunc "r" "new" 0; impFunc "r" "rep" 0; impFunc "r" "drop" 1 ]
                [ 0; 0; 0; 0 ] 0 0
                [ expFunc "make" 3; expFunc "consume" 4; expFunc "peek" 5; expFunc "peek_trap" 6 ]
                [ // make(rep) -> own<R>
                  codeBody [] (cat [ opLocalGet 0; opCall 0 ])
                  // consume(h) -> rep (reads rep, drops h)
                  codeBody [ (1, i32t) ] (cat [
                      opLocalGet 0; opCall 1; opLocalSet 1
                      opLocalGet 0; opCall 2
                      opLocalGet 1
                  ])
                  // peek(h) -> rep
                  codeBody [] (cat [ opLocalGet 0; opCall 1 ])
                  // peek_trap(h) -> traps via div-by-zero
                  codeBody [] (cat [ opLocalGet 0; opCall 1; opI32Const 0; opI32DivS ]) ]
                []
        buildComponent [
            compCoreModSec dtorMod                                         // coreMod 0
            compCoreModSec apiMod                                          // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]               // coreInst 0
            compAliasSec [
                compAliasCoreExport 0x00uy 0 "dtor"                        // coreFunc 0
                compAliasCoreExport 0x00uy 0 "dtor_count"                  // coreFunc 1
                compAliasCoreExport 0x00uy 0 "dtor_val"                    // coreFunc 2
            ]
            compTypeSec [
                compTypeResource i32t (Some 0)                             // type 0: R
                [| 0x69uy; 0x00uy |]                                       // type 1: own<R>
                [| 0x68uy; 0x00uy |]                                       // type 2: borrow<R>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "rep"; [| 0x79uy; 0x00uy; 0x01uy |] ] // type 3: (u32)->own<R>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "h"; [| 0x01uy; 0x00uy; 0x79uy |] ]   // type 4: (own<R>)->u32
                cat [ [| 0x40uy; 0x01uy |]; wasmName "h"; [| 0x02uy; 0x00uy; 0x79uy |] ]   // type 5: (borrow<R>)->u32
            ]
            compCanonSec [
                compCanonResourceNew 0                                     // coreFunc 3
                compCanonResourceRep 0                                     // coreFunc 4
                compCanonResourceDrop 0                                    // coreFunc 5
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("new", 0x00uy, 3)
                    ("rep", 0x00uy, 4)
                    ("drop", 0x00uy, 5)
                ]
            ]
            compCoreInstSec [
                compCoreInstInstantiate 1 [ ("r", 1) ]                     // coreInst 2
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 2 "make"                        // coreFunc 6
                compAliasCoreExport 0x00uy 2 "consume"                     // coreFunc 7
                compAliasCoreExport 0x00uy 2 "peek"                        // coreFunc 8
                compAliasCoreExport 0x00uy 2 "peek_trap"                   // coreFunc 9
            ]
            compCanonSec [
                compCanonLift 6 [] 3                                       // compFunc 0: make
                compCanonLift 7 [] 4                                       // compFunc 1: consume
                compCanonLift 8 [] 5                                       // compFunc 2: peek
                compCanonLift 9 [] 5                                       // compFunc 3: peek-trap
            ]
            compExportSec [
                compExport false "make" 0x01uy 0
                compExport false "consume" 0x01uy 1
                compExport false "peek" 0x01uy 2
                compExport false "peek-trap" 0x01uy 3
                compExportCoreFunc "dtor-count" 1
                compExportCoreFunc "dtor-val" 2
            ]
        ]

    let hOB = createHost emptyCapabilities
    match instantiateComponent hOB compOwnBorrow 50000 1 with
    | Err e -> check (sprintf "w5-ob-comp-inst (%A)" e) false
    | Ok lc ->
        let lcOwner = componentOwnerId lc
        // 1. make returns own<R> transferred to Host (owner 0)
        let hostH =
            match callComponentExportTyped lc "make" [| CValU32 777u |] 10000 with
            | Ok (Some (CValOwn hh)) -> hh
            | _ -> -1
        check "w5-ob-make-returns-own" (hostH > 0 && activeOwnedResourceCount hOB 0 = 1 && activeOwnedResourceCount hOB lcOwner = 0)
        // 2. Host peeks via borrow<R> -> callee reads rep, borrow count returns to 0
        check "w5-ob-peek-ok" (
            callComponentExportTyped lc "peek" [| CValBorrow hostH |] 10000 = Ok (Some (CValU32 777u))
            && guestResourceBorrowCount hOB hostH = Ok 0)
        // 3. Host calls peek-trap via borrow<R> -> traps, STILL decrements borrow count to 0!
        check "w5-ob-peek-trap-releases-borrow" (
            callComponentExportTyped lc "peek-trap" [| CValBorrow hostH |] 10000 = Err Inval
            && guestResourceBorrowCount hOB hostH = Ok 0)
        // 4. Host transfers own<R> back into component via consume -> source invalidated, dtor invoked!
        check "w5-ob-consume-ok" (
            callComponentExportTyped lc "consume" [| CValOwn hostH |] 10000 = Ok (Some (CValU32 777u))
            && activeGuestResourceCount hOB = 0
            && (match callComponentExport lc "dtor-count" [||] 10000 with Ok r -> r.ReturnValue = 1L | _ -> false)
            && (match callComponentExport lc "dtor-val" [| 0L |] 10000 with Ok r -> r.ReturnValue = 777L | _ -> false))
        // 5. Re-using transferred host handle fails closed with Err BadF
        check "w5-ob-stale-host-handle" (
            callComponentExportTyped lc "consume" [| CValOwn hostH |] 10000 = Err BadF)
        // 6. make -> drop directly from Host (owner 0) still runs component's original Wasm dtor via DtorOwnerId!
        let hostH2 =
            match callComponentExportTyped lc "make" [| CValU32 888u |] 10000 with
            | Ok (Some (CValOwn hh)) -> hh
            | _ -> -1
        let rTypeGuessed =
            let mutable found = 0
            for rt = 1 to 16 do
                if found = 0 && (match guestResourceRep hOB 0 rt hostH2 with Ok 888L -> true | _ -> false) then
                    found <- rt
            found
        check "w5-ob-host-drop-runs-guest-dtor" (
            rTypeGuessed > 0
            && guestResourceDrop hOB 0 rTypeGuessed hostH2 = Ok ()
            && (match callComponentExport lc "dtor-count" [||] 10000 with Ok r -> r.ReturnValue = 2L | _ -> false)
            && (match callComponentExport lc "dtor-val" [| 1L |] 10000 with Ok r -> r.ReturnValue = 888L | _ -> false))

    // --- C. Cross-Owner Nested Component TypedBridge (own<T> transfer + borrow<T> Busy + trap unwind) ---
    let consumerChild =
        let modB =
            buildWasm
                [ funcType [ i32t ] [ i32t ]; funcType [ i32t ] [] ]
                [ impFunc "r" "rep" 0; impFunc "r" "drop" 1; impFunc "cb" "try_drop" 0 ]
                [ 0; 0; 0; 0 ] 0 0
                [ expFunc "take_own" 3; expFunc "read_borrow" 4; expFunc "borrow_try_drop" 5; expFunc "borrow_trap" 6 ]
                [ // take_own(h) -> rep, drops h in owner B
                  codeBody [ (1, i32t) ] (cat [
                      opLocalGet 0; opCall 0; opLocalSet 1
                      opLocalGet 0; opCall 1
                      opLocalGet 1
                  ])
                  // read_borrow(bh) -> rep
                  codeBody [] (cat [ opLocalGet 0; opCall 0 ])
                  // borrow_try_drop(bh) -> calls cb.try_drop(bh) (tries dropping caller's handle while borrowed!)
                  codeBody [] (cat [ opLocalGet 0; opCall 2 ])
                  // borrow_trap(bh) -> div0 trap
                  codeBody [] (cat [ opLocalGet 0; opCall 0; opI32Const 0; opI32DivS ]) ]
                []
        buildComponent [
            compImportSec [
                cat [ compName false "r"; [| 0x03uy; 0x01uy |] ] // type 0: imported resource R
            ]
            compTypeSec [
                [| 0x69uy; 0x00uy |]                                       // type 1: own<R>
                [| 0x68uy; 0x00uy |]                                       // type 2: borrow<R>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "h"; [| 0x01uy; 0x00uy; 0x79uy |] ] // type 3: (own<R>)->u32
                cat [ [| 0x40uy; 0x01uy |]; wasmName "h"; [| 0x02uy; 0x00uy; 0x79uy |] ] // type 4: (borrow<R>)->u32
            ]
            compImportSec [
                compImportFunc false "try-drop" 4                          // compFunc 0: (borrow<R>)->u32
            ]
            compCanonSec [
                compCanonResourceRep 0                                     // coreFunc 0
                compCanonResourceDrop 0                                    // coreFunc 1
                compCanonLower 0 []                                        // coreFunc 2
            ]
            compCoreInstSec [
                compCoreInstFromExports [ ("rep", 0x00uy, 0); ("drop", 0x00uy, 1) ]
                compCoreInstFromExports [ ("try_drop", 0x00uy, 2) ]
            ]
            compCoreModSec modB
            compCoreInstSec [ compCoreInstInstantiate 0 [ ("r", 0); ("cb", 1) ] ]
            compAliasSec [
                compAliasCoreExport 0x00uy 2 "take_own"                    // coreFunc 3
                compAliasCoreExport 0x00uy 2 "read_borrow"                 // coreFunc 4
                compAliasCoreExport 0x00uy 2 "borrow_try_drop"             // coreFunc 5
                compAliasCoreExport 0x00uy 2 "borrow_trap"                 // coreFunc 6
            ]
            compCanonSec [
                compCanonLift 3 [] 3                                       // compFunc 1: take-own
                compCanonLift 4 [] 4                                       // compFunc 2: read-borrow
                compCanonLift 5 [] 4                                       // compFunc 3: borrow-try-drop
                compCanonLift 6 [] 4                                       // compFunc 4: borrow-trap
            ]
            compExportSec [
                compExport false "take-own" 0x01uy 1
                compExport false "read-borrow" 0x01uy 2
                compExport false "borrow-try-drop" 0x01uy 3
                compExport false "borrow-trap" 0x01uy 4
            ]
        ]

    // Parent defines R + dtorMod + stub try-drop, instantiates consumerChild as B, calls B via TypedBridge
    let dtorModP =
        buildWasm
            [ funcType [ i32t ] []; funcType [] [ i32t ]; funcType [ i32t ] [ i32t ] ]
            []
            [ 0; 1; 2; 0; 1 ] 1 1
            [ expMem "memory" 0
              expFunc "dtor" 0
              expFunc "dtor_count" 1
              expFunc "dtor_val" 2
              expFunc "save_h" 3
              expFunc "load_h" 4 ]
            [ codeBody [ (1, i32t) ] (cat [
                  opI32Const 0; opI32Load 0; opLocalSet 1
                  opI32Const 4; opLocalGet 1; opI32Const 4; [| 0x6Cuy |]; opI32Add
                  opLocalGet 0; opI32Store 0
                  opI32Const 0; opLocalGet 1; opI32Const 1; opI32Add; opI32Store 0
              ])
              codeBody [] (cat [ opI32Const 0; opI32Load 0 ])
              codeBody [] (cat [ opI32Const 4; opLocalGet 0; opI32Const 4; [| 0x6Cuy |]; opI32Add; opI32Load 0 ])
              codeBody [] (cat [ opI32Const 256; opLocalGet 0; opI32Store 0 ])
              codeBody [] (cat [ opI32Const 256; opI32Load 0 ]) ]
            []
    let dropSavedModP =
        buildWasm
            [ funcType [ i32t ] [ i32t ]; funcType [] [ i32t ]; funcType [ i32t ] [] ]
            [ impFunc "mem" "load_h" 1; impFunc "r" "drop" 2 ]
            [ 0 ] 0 0
            [ expFunc "try_drop" 2 ]
            [ codeBody [] (cat [ opCall 0; opCall 1; opI32Const 0 ]) ]
            []
    let callerModP =
        buildWasm
            [ funcType [ i32t ] [ i32t ]; funcType [ i32t ] [] ]
            [ impFunc "r" "new" 0
              impFunc "r" "rep" 0
              impFunc "r" "drop" 1
              impFunc "b" "take_own" 0
              impFunc "b" "read_borrow" 0
              impFunc "b" "borrow_trap" 0
              impFunc "b" "borrow_try_drop" 0
              impFunc "mem" "save_h" 1 ]
            [ 0; 0; 0; 0; 0; 0 ] 0 0
            [ expFunc "xfer_own" 8
              expFunc "xfer_borrow_then_drop" 9
              expFunc "xfer_borrow_trap_then_drop" 10
              expFunc "make_raw" 11
              expFunc "drop_raw" 12
              expFunc "xfer_borrow_try_drop_busy" 13 ]
            [ // xfer_own(rep): h = r.new(rep); return b.take_own(h)
              codeBody [] (cat [ opLocalGet 0; opCall 0; opCall 3 ])
              // xfer_borrow_then_drop(rep): h = r.new(rep); v = b.read_borrow(h); r.drop(h); return v
              codeBody [ (2, i32t) ] (cat [
                  opLocalGet 0; opCall 0; opLocalSet 1
                  opLocalGet 1; opCall 4; opLocalSet 2
                  opLocalGet 1; opCall 2
                  opLocalGet 2
              ])
              // xfer_borrow_trap_then_drop(rep): h = r.new(rep); return b.borrow_trap(h) (should trap & release borrow)
              codeBody [] (cat [ opLocalGet 0; opCall 0; opCall 5 ])
              // make_raw(rep)
              codeBody [] (cat [ opLocalGet 0; opCall 0 ])
              // drop_raw(h)
              codeBody [] (cat [ opLocalGet 0; opCall 2; opI32Const 0 ])
              // xfer_borrow_try_drop_busy(rep): h = r.new(rep); mem.save_h(h); return b.borrow_try_drop(h)
              codeBody [ (1, i32t) ] (cat [
                  opLocalGet 0; opCall 0; opLocalTee 1
                  opCall 7
                  opLocalGet 1; opCall 6
              ]) ]
            []

    let crossComp =
        buildComponent [
            compCoreModSec dtorModP                                        // coreMod 0
            compCoreModSec dropSavedModP                                   // coreMod 1
            compCoreModSec callerModP                                      // coreMod 2
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]               // coreInst 0 (dtorModP)
            compAliasSec [
                compAliasCoreExport 0x00uy 0 "dtor"                        // coreFunc 0
                compAliasCoreExport 0x00uy 0 "dtor_count"                  // coreFunc 1
                compAliasCoreExport 0x00uy 0 "dtor_val"                    // coreFunc 2
                compAliasCoreExport 0x00uy 0 "save_h"                      // coreFunc 3
                compAliasCoreExport 0x00uy 0 "load_h"                      // coreFunc 4
            ]
            compTypeSec [
                compTypeResource i32t (Some 0)                             // type 0: R
                [| 0x69uy; 0x00uy |]                                       // type 1: own<R>
                [| 0x68uy; 0x00uy |]                                       // type 2: borrow<R>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "h"; [| 0x01uy; 0x00uy; 0x79uy |] ] // type 3: (own<R>)->u32
                cat [ [| 0x40uy; 0x01uy |]; wasmName "h"; [| 0x02uy; 0x00uy; 0x79uy |] ] // type 4: (borrow<R>)->u32
            ]
            compCanonSec [
                compCanonResourceNew 0                                     // coreFunc 5
                compCanonResourceRep 0                                     // coreFunc 6
                compCanonResourceDrop 0                                    // coreFunc 7
            ]
            compCoreInstSec [
                compCoreInstFromExports [ ("load_h", 0x00uy, 4) ]          // coreInst 1 (mem load)
                compCoreInstFromExports [ ("new", 0x00uy, 5); ("rep", 0x00uy, 6); ("drop", 0x00uy, 7) ] // coreInst 2 (r)
                compCoreInstFromExports [ ("save_h", 0x00uy, 3) ]          // coreInst 3 (mem save)
            ]
            compCoreInstSec [
                compCoreInstInstantiate 1 [ ("mem", 1); ("r", 2) ]         // coreInst 4 (dropSavedModP)
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 4 "try_drop"                    // coreFunc 8
            ]
            compCanonSec [
                compCanonLift 8 [] 4                                       // compFunc 0: try-drop (calls r.drop(saved_h))
            ]
            (0x04uy, consumerChild)                                        // nestedComp 0
            compInstSec [
                compInstInstantiate 0 [ ("r", 0x03uy, None, 0); ("try-drop", 0x01uy, None, 0) ] // compInst 0: B
            ]
            compAliasSec [
                compAliasExport 0x01uy 0 "take-own"                        // compFunc 1
                compAliasExport 0x01uy 0 "read-borrow"                     // compFunc 2
                compAliasExport 0x01uy 0 "borrow-trap"                     // compFunc 3
                compAliasExport 0x01uy 0 "borrow-try-drop"                 // compFunc 4
            ]
            compCanonSec [
                compCanonLower 1 []                                        // coreFunc 9: b.take_own
                compCanonLower 2 []                                        // coreFunc 10: b.read_borrow
                compCanonLower 3 []                                        // coreFunc 11: b.borrow_trap
                compCanonLower 4 []                                        // coreFunc 12: b.borrow_try_drop
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("take_own", 0x00uy, 9)
                    ("read_borrow", 0x00uy, 10)
                    ("borrow_trap", 0x00uy, 11)
                    ("borrow_try_drop", 0x00uy, 12) ]                      // coreInst 5 (b)
            ]
            compCoreInstSec [
                compCoreInstInstantiate 2 [ ("r", 2); ("b", 5); ("mem", 3) ] // coreInst 6 (callerModP)
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 6 "xfer_own"                    // coreFunc 13
                compAliasCoreExport 0x00uy 6 "xfer_borrow_then_drop"       // coreFunc 14
                compAliasCoreExport 0x00uy 6 "xfer_borrow_trap_then_drop"  // coreFunc 15
                compAliasCoreExport 0x00uy 6 "make_raw"                    // coreFunc 16
                compAliasCoreExport 0x00uy 6 "drop_raw"                    // coreFunc 17
                compAliasCoreExport 0x00uy 6 "xfer_borrow_try_drop_busy"   // coreFunc 18
            ]
            compExportSec [
                compExport false "b" 0x05uy 0
                compExportCoreFunc "xfer_own" 13
                compExportCoreFunc "xfer_borrow_then_drop" 14
                compExportCoreFunc "xfer_borrow_trap_then_drop" 15
                compExportCoreFunc "make_raw" 16
                compExportCoreFunc "drop_raw" 17
                compExportCoreFunc "xfer_borrow_try_drop_busy" 18
                compExportCoreFunc "dtor_count" 1
                compExportCoreFunc "dtor_val" 2
            ]
        ]

    let hCross = createHost emptyCapabilities
    match instantiateComponent hCross crossComp 50000 1 with
    | Err e -> check (sprintf "w5-cross-inst (%A)" e) false
    | Ok lc ->
        let oParent = componentOwnerId lc
        let oChild = match componentInstanceOwnerId lc "b" with Ok o -> o | Err _ -> -1
        check "w5-cross-distinct-owners" (oParent > 0 && oChild > oParent)
        // 1. own<R> transferred parent -> child B -> dropped in B -> invokes parent's guest Wasm dtor!
        check "w5-cross-own-xfer-and-drop" (
            (match callComponentExport lc "xfer_own" [| 1234L |] 20000 with Ok r -> r.ReturnValue = 1234L | _ -> false)
            && activeGuestResourceCount hCross = 0
            && (match callComponentExport lc "dtor_count" [||] 10000 with Ok r -> r.ReturnValue = 1L | _ -> false)
            && (match callComponentExport lc "dtor_val" [| 0L |] 10000 with Ok r -> r.ReturnValue = 1234L | _ -> false))
        // 2. borrow<R> parent -> child B -> reads rep -> returns -> parent drops cleanly (dtor count = 2)!
        check "w5-cross-borrow-then-drop" (
            (match callComponentExport lc "xfer_borrow_then_drop" [| 5678L |] 20000 with Ok r -> r.ReturnValue = 5678L | _ -> false)
            && activeGuestResourceCount hCross = 0
            && (match callComponentExport lc "dtor_count" [||] 10000 with Ok r -> r.ReturnValue = 2L | _ -> false)
            && (match callComponentExport lc "dtor_val" [| 1L |] 10000 with Ok r -> r.ReturnValue = 5678L | _ -> false))
        // 3. borrow<R> parent -> child B -> child TRAPS -> trampoline unwinds borrow -> parent's handle LendCount is 0!
        let preCount = activeGuestResourceCount hCross
        check "w5-cross-borrow-trap-unwinds" (
            (match callComponentExport lc "xfer_borrow_trap_then_drop" [| 9012L |] 20000 with Err Inval -> true | _ -> false)
            && activeGuestResourceCount hCross = preCount + 1)
        // Find the surviving handle in parent and verify LendCount = 0
        let mutable leakedH = 0
        for hTry = 1 to 64 do
            if leakedH = 0 && guestResourceBorrowCount hCross hTry = Ok 0 then
                leakedH <- hTry
        check "w5-cross-borrow-trap-lendcount-0" (leakedH > 0)
        // 4. Live drop-while-borrowed via nested callback MUST fail with Err Busy, unwind borrow count to 0!
        let preBusyCount = activeGuestResourceCount hCross
        check "w5-cross-borrow-drop-while-borrowed-busy" (
            (match callComponentExport lc "xfer_borrow_try_drop_busy" [| 4444L |] 20000 with Err Busy -> true | _ -> false)
            && activeGuestResourceCount hCross = preBusyCount + 1
            && (match callComponentExport lc "dtor_count" [||] 10000 with Ok r -> r.ReturnValue = 2L | _ -> false))
        // 5. Revoking borrower child releases lend count on parent handle cleanly
        let pHandle = match callComponentExport lc "make_raw" [| 3333L |] 10000 with Ok r -> int r.ReturnValue | _ -> -1
        let rTypeP =
            let mutable found = 0
            for rt = 1 to 16 do
                if found = 0 && (match guestResourceRep hCross oParent rt pHandle with Ok 3333L -> true | _ -> false) then
                    found <- rt
            found
        let crossBh = match guestResourceBorrowBegin hCross oParent oChild rTypeP pHandle with Ok x -> x | Err _ -> -1
        check "w5-cross-borrow-busy-before-revoke" (
            crossBh > 0
            && guestResourceDrop hCross oParent rTypeP pHandle = Err Busy)
        check "w5-cross-revoke-borrower" (revokeComponentInstance lc "b" = Ok ())
        check "w5-cross-borrow-released-by-revoke" (
            guestResourceBorrowCount hCross pHandle = Ok 0
            && guestResourceDrop hCross oParent rTypeP pHandle = Ok ())

// ============================================================================
// 23. Wave 6: Spec s/u Tag Ordering, Compound own<T> Bridges, Multi-Hop Borrow
// ============================================================================

let testWave6 () =
    let compExportCoreFunc (name: string) (idx: int) : byte[] =
        cat [ [| 0x00uy |]; wasmName name; [| 0x00uy; 0x00uy |]; lebU32 (uint32 idx); [| 0x00uy |] ]
    // --- A. Component Model binary spec s/u primitive tag ordering (0x7E..0x77) ---
    let primIdMod =
        buildWasm
            [ funcType [ i32t ] [ i32t ]; funcType [ i64t ] [ i64t ] ]
            []
            [ 0; 1 ] 0 0
            [ expFunc "id32" 0; expFunc "id64" 1 ]
            [ codeBody [] (opLocalGet 0)
              codeBody [] (opLocalGet 0) ]
            []
    let primTagsComp =
        buildComponent [
            compCoreModSec primIdMod
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [
                compAliasCoreExport 0x00uy 0 "id32" // coreFunc 0
                compAliasCoreExport 0x00uy 0 "id64" // coreFunc 1
            ]
            compTypeSec [
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x7Euy; 0x00uy; 0x7Euy |] ] // 0: (s8)->s8
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x7Duy; 0x00uy; 0x7Duy |] ] // 1: (u8)->u8
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x7Cuy; 0x00uy; 0x7Cuy |] ] // 2: (s16)->s16
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x7Buy; 0x00uy; 0x7Buy |] ] // 3: (u16)->u16
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x7Auy; 0x00uy; 0x7Auy |] ] // 4: (s32)->s32
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x00uy; 0x79uy |] ] // 5: (u32)->u32
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x78uy; 0x00uy; 0x78uy |] ] // 6: (s64)->s64
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x77uy; 0x00uy; 0x77uy |] ] // 7: (u64)->u64
            ]
            compCanonSec [
                compCanonLift 0 [] 0
                compCanonLift 0 [] 1
                compCanonLift 0 [] 2
                compCanonLift 0 [] 3
                compCanonLift 0 [] 4
                compCanonLift 0 [] 5
                compCanonLift 1 [] 6
                compCanonLift 1 [] 7
            ]
            compExportSec [
                compExport false "s8" 0x01uy 0
                compExport false "u8" 0x01uy 1
                compExport false "s16" 0x01uy 2
                compExport false "u16" 0x01uy 3
                compExport false "s32" 0x01uy 4
                compExport false "u32" 0x01uy 5
                compExport false "s64" 0x01uy 6
                compExport false "u64" 0x01uy 7
            ]
        ]

    let hPrim = createHost emptyCapabilities
    match instantiateComponent hPrim primTagsComp 20000 1 with
    | Err e -> check (sprintf "w6-prim-inst (%A)" e) false
    | Ok lc ->
        check "w6-tag-7E-s8" (callComponentExportTyped lc "s8" [| CValS8 -42 |] 5000 = Ok (Some (CValS8 -42)))
        check "w6-tag-7E-s8-rejects-u8" (callComponentExportTyped lc "s8" [| CValU8 42uy |] 5000 = Err Inval)
        check "w6-tag-7D-u8" (callComponentExportTyped lc "u8" [| CValU8 200uy |] 5000 = Ok (Some (CValU8 200uy)))
        check "w6-tag-7D-u8-rejects-s8" (callComponentExportTyped lc "u8" [| CValS8 -1 |] 5000 = Err Inval)
        check "w6-tag-7C-s16" (callComponentExportTyped lc "s16" [| CValS16 -1234 |] 5000 = Ok (Some (CValS16 -1234)))
        check "w6-tag-7C-s16-rejects-u16" (callComponentExportTyped lc "s16" [| CValU16 1234 |] 5000 = Err Inval)
        check "w6-tag-7B-u16" (callComponentExportTyped lc "u16" [| CValU16 50000 |] 5000 = Ok (Some (CValU16 50000)))
        check "w6-tag-7B-u16-rejects-s16" (callComponentExportTyped lc "u16" [| CValS16 -1 |] 5000 = Err Inval)
        check "w6-tag-7A-s32" (callComponentExportTyped lc "s32" [| CValS32 -123456 |] 5000 = Ok (Some (CValS32 -123456)))
        check "w6-tag-7A-s32-rejects-u32" (callComponentExportTyped lc "s32" [| CValU32 1u |] 5000 = Err Inval)
        check "w6-tag-79-u32" (callComponentExportTyped lc "u32" [| CValU32 0x80000005u |] 5000 = Ok (Some (CValU32 0x80000005u)))
        check "w6-tag-79-u32-rejects-s32" (callComponentExportTyped lc "u32" [| CValS32 1 |] 5000 = Err Inval)
        check "w6-tag-78-s64" (callComponentExportTyped lc "s64" [| CValS64 -9876543210L |] 5000 = Ok (Some (CValS64 -9876543210L)))
        check "w6-tag-78-s64-rejects-u64" (callComponentExportTyped lc "s64" [| CValU64 1UL |] 5000 = Err Inval)
        check "w6-tag-77-u64" (callComponentExportTyped lc "u64" [| CValU64 0xFEDCBA9876543210UL |] 5000 = Ok (Some (CValU64 0xFEDCBA9876543210UL)))
        check "w6-tag-77-u64-rejects-s64" (callComponentExportTyped lc "u64" [| CValS64 1L |] 5000 = Err Inval)

    // Helper: bump cabi_realloc body (mem[0] holds bump pointer)
    let reallocBody =
        codeBody [ (1, i32t) ] (cat [
            opI32Const 0; opI32Load 0
            opLocalGet 2; opI32Const 1; opI32Sub; opI32Add
            opI32Const 0; opLocalGet 2; opI32Sub; [| 0x71uy |]
            opLocalTee 4
            opI32Const 0; opLocalGet 4; opLocalGet 3; opI32Add; opI32Store 0
            opLocalGet 4
        ])

    // --- B. Compound own<T> across TypedBridge (list, option, result + indirect retptr) ---
    let compoundChild =
        let modC =
            buildWasm
                [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ]   // 0: cabi_realloc
                  funcType [ i32t ] [ i32t ]                     // 1: (i32)->i32
                  funcType [ i32t ] []                           // 2: (i32)->()
                  funcType [ i32t; i32t ] [ i32t ]               // 3: (i32,i32)->i32
                  funcType [ i32t; i32t; i32t ] [ i32t ] ]       // 4: (i32,i32,i32)->i32 (unused)
                [ impFunc "r" "new" 1                            // fn 0
                  impFunc "r" "rep" 1                            // fn 1
                  impFunc "r" "drop" 2 ]                         // fn 2
                [ 0; 3; 3; 3; 3; 3; 3; 3 ] 1 1
                [ expMem "memory" 0
                  expFunc "cabi_realloc" 3
                  expFunc "take_list" 4
                  expFunc "make_list" 5
                  expFunc "take_opt" 6
                  expFunc "make_opt" 7
                  expFunc "take_res" 8
                  expFunc "make_res" 9
                  expFunc "make_bad_opt" 10 ]
                [ // fn 3: cabi_realloc
                  reallocBody
                  // fn 4: take_list(ptr, len) -> sum of reps (drops every handle)
                  codeBody [ (3, i32t) ] (cat [ // locals: 2=i, 3=sum, 4=h
                      opI32Const 0; opLocalSet 2
                      opI32Const 0; opLocalSet 3
                      [| 0x02uy; 0x40uy |]       // block
                      opLoopVoid                  // loop
                      opLocalGet 2; opLocalGet 1; [| 0x4Fuy |] // i >=_u len
                      [| 0x0Duy; 0x01uy |]        // br_if 1 (break)
                      opLocalGet 0; opLocalGet 2; opI32Const 4; [| 0x6Cuy |]; opI32Add; opI32Load 0
                      opLocalTee 4
                      opCall 1; opLocalGet 3; opI32Add; opLocalSet 3
                      opLocalGet 4; opCall 2
                      opLocalGet 2; opI32Const 1; opI32Add; opLocalSet 2
                      opBr 0
                      opEnd; opEnd
                      opLocalGet 3
                  ])
                  // fn 5: make_list(a, b) -> retptr (mem 512: ptr=528, len=2; mem 528: [h1, h2])
                  codeBody [] (cat [
                      opI32Const 528; opLocalGet 0; opCall 0; opI32Store 0
                      opI32Const 532; opLocalGet 1; opCall 0; opI32Store 0
                      opI32Const 512; opI32Const 528; opI32Store 0
                      opI32Const 516; opI32Const 2; opI32Store 0
                      opI32Const 512
                  ])
                  // fn 6: take_opt(tag, h) -> if tag=0 then 0 else rep(h) & drop(h)
                  codeBody [ (1, i32t) ] (cat [ // local 2=rep
                      opLocalGet 0; [| 0x45uy |]
                      [| 0x04uy; 0x7Fuy |]        // if (result i32)
                      opI32Const 0
                      [| 0x05uy |]                // else
                      opLocalGet 1; opCall 1; opLocalSet 2
                      opLocalGet 1; opCall 2
                      opLocalGet 2
                      opEnd
                  ])
                  // fn 7: make_opt(flag, rep) -> retptr (mem 544)
                  codeBody [] (cat [
                      opLocalGet 0; [| 0x45uy |]
                      [| 0x04uy; 0x40uy |]
                      opI32Const 544; opI32Const 0; [| 0x3Auy; 0x00uy; 0x00uy |]
                      [| 0x05uy |]
                      opI32Const 544; opI32Const 1; [| 0x3Auy; 0x00uy; 0x00uy |]
                      opI32Const 548; opLocalGet 1; opCall 0; opI32Store 0
                      opEnd
                      opI32Const 544
                  ])
                  // fn 8: take_res(tag, val) -> if tag=0 then rep(val)&drop(val) else 10000+val
                  codeBody [ (1, i32t) ] (cat [
                      opLocalGet 0; [| 0x45uy |]
                      [| 0x04uy; 0x7Fuy |]
                      opLocalGet 1; opCall 1; opLocalSet 2
                      opLocalGet 1; opCall 2
                      opLocalGet 2
                      [| 0x05uy |]
                      opI32Const 10000; opLocalGet 1; opI32Add
                      opEnd
                  ])
                  // fn 9: make_res(is_err, v) -> retptr (mem 560)
                  codeBody [] (cat [
                      opLocalGet 0; [| 0x45uy |]
                      [| 0x04uy; 0x40uy |]
                      opI32Const 560; opI32Const 0; [| 0x3Auy; 0x00uy; 0x00uy |]
                      opI32Const 564; opLocalGet 1; opCall 0; opI32Store 0
                      [| 0x05uy |]
                      opI32Const 560; opI32Const 1; [| 0x3Auy; 0x00uy; 0x00uy |]
                      opI32Const 564; opLocalGet 1; opI32Store 0
                      opEnd
                      opI32Const 560
                  ])
                  // fn 10: make_bad_opt(flag, rep) -> invalid option tag 2 at mem 576
                  codeBody [] (cat [
                      opI32Const 576; opI32Const 2; [| 0x3Auy; 0x00uy; 0x00uy |]
                      opI32Const 580; opI32Const 0; opI32Store 0
                      opI32Const 576
                  ]) ]
                [ dataSeg 0 (BitConverter.GetBytes(1024u)) ]
        buildComponent [
            compImportSec [
                cat [ compName false "r"; [| 0x03uy; 0x01uy |] ]                       // type 0: resource R
            ]
            compTypeSec [
                [| 0x69uy; 0x00uy |]                                                   // type 1: own<R>
                [| 0x70uy; 0x01uy |]                                                   // type 2: list<own<R>>
                [| 0x6Buy; 0x01uy |]                                                   // type 3: option<own<R>>
                [| 0x6Auy; 0x01uy; 0x01uy; 0x01uy; 0x79uy |]                           // type 4: result<own<R>, u32>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "xs"; [| 0x02uy; 0x00uy; 0x79uy |] ] // type 5: (list<own<R>>)->u32
                cat [ [| 0x40uy; 0x02uy |]; wasmName "a"; [| 0x79uy |]; wasmName "b"; [| 0x79uy; 0x00uy; 0x02uy |] ] // type 6: (u32,u32)->list<own<R>>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x03uy; 0x00uy; 0x79uy |] ] // type 7: (option<own<R>>)->u32
                cat [ [| 0x40uy; 0x02uy |]; wasmName "f"; [| 0x79uy |]; wasmName "r"; [| 0x79uy; 0x00uy; 0x03uy |] ] // type 8: (u32,u32)->option<own<R>>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x04uy; 0x00uy; 0x79uy |] ] // type 9: (result<own<R>,u32>)->u32
                cat [ [| 0x40uy; 0x02uy |]; wasmName "e"; [| 0x79uy |]; wasmName "v"; [| 0x79uy; 0x00uy; 0x04uy |] ] // type 10: (u32,u32)->result<own<R>,u32>
            ]
            compCanonSec [
                compCanonResourceNew 0                                                 // coreFunc 0
                compCanonResourceRep 0                                                 // coreFunc 1
                compCanonResourceDrop 0                                                // coreFunc 2
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("new", 0x00uy, 0)
                    ("rep", 0x00uy, 1)
                    ("drop", 0x00uy, 2)
                ]
            ]
            compCoreModSec modC
            compCoreInstSec [ compCoreInstInstantiate 0 [ ("r", 0) ] ]                 // coreInst 1
            compAliasSec [
                compAliasCoreExport 0x02uy 1 "memory"                                  // coreMem 0
                compAliasCoreExport 0x00uy 1 "cabi_realloc"                            // coreFunc 3
                compAliasCoreExport 0x00uy 1 "take_list"                               // coreFunc 4
                compAliasCoreExport 0x00uy 1 "make_list"                               // coreFunc 5
                compAliasCoreExport 0x00uy 1 "take_opt"                                // coreFunc 6
                compAliasCoreExport 0x00uy 1 "make_opt"                                // coreFunc 7
                compAliasCoreExport 0x00uy 1 "take_res"                                // coreFunc 8
                compAliasCoreExport 0x00uy 1 "make_res"                                // coreFunc 9
                compAliasCoreExport 0x00uy 1 "make_bad_opt"                            // coreFunc 10
            ]
            compCanonSec [
                compCanonLift 4 [ compCanonOptMem 0; compCanonOptRealloc 3 ] 5         // compFunc 0: take-list
                compCanonLift 5 [ compCanonOptMem 0 ] 6                                // compFunc 1: make-list
                compCanonLift 6 [] 7                                                   // compFunc 2: take-opt
                compCanonLift 7 [ compCanonOptMem 0 ] 8                                // compFunc 3: make-opt
                compCanonLift 8 [] 9                                                   // compFunc 4: take-res
                compCanonLift 9 [ compCanonOptMem 0 ] 10                               // compFunc 5: make-res
                compCanonLift 10 [ compCanonOptMem 0 ] 8                               // compFunc 6: make-bad-opt
            ]
            compExportSec [
                compExport false "take-list" 0x01uy 0
                compExport false "make-list" 0x01uy 1
                compExport false "take-opt" 0x01uy 2
                compExport false "make-opt" 0x01uy 3
                compExport false "take-res" 0x01uy 4
                compExport false "make-res" 0x01uy 5
                compExport false "make-bad-opt" 0x01uy 6
            ]
        ]

    let dtorMemModW6 =
        buildWasm
            [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ]   // 0: cabi_realloc
              funcType [ i32t ] []                           // 1: dtor
              funcType [] [ i32t ]                           // 2: dtor_count
              funcType [ i32t ] [ i32t ]                     // 3: dtor_val / load32 / load8
              funcType [ i32t; i32t ] [] ]                   // 4: store32
            []
            [ 0; 1; 2; 3; 3; 4; 3 ] 1 1
            [ expMem "memory" 0
              expFunc "cabi_realloc" 0
              expFunc "dtor" 1
              expFunc "dtor_count" 2
              expFunc "dtor_val" 3
              expFunc "load32" 4
              expFunc "store32" 5
              expFunc "load8" 6 ]
            [ reallocBody
              codeBody [ (1, i32t) ] (cat [
                  opI32Const 4; opI32Load 0; opLocalSet 1
                  opI32Const 8; opLocalGet 1; opI32Const 4; [| 0x6Cuy |]; opI32Add
                  opLocalGet 0; opI32Store 0
                  opI32Const 4; opLocalGet 1; opI32Const 1; opI32Add; opI32Store 0
              ])
              codeBody [] (cat [ opI32Const 4; opI32Load 0 ])
              codeBody [] (cat [ opI32Const 8; opLocalGet 0; opI32Const 4; [| 0x6Cuy |]; opI32Add; opI32Load 0 ])
              codeBody [] (cat [ opLocalGet 0; opI32Load 0 ])
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opI32Store 0 ])
              codeBody [] (cat [ opLocalGet 0; [| 0x2Duy; 0x00uy; 0x00uy |] ]) ]
            [ dataSeg 0 (BitConverter.GetBytes(1024u)) ]

    let callerCompoundMod =
        buildWasm
            [ funcType [ i32t ] [ i32t ]                   // 0: (i32)->i32
              funcType [ i32t ] []                         // 1: (i32)->()
              funcType [ i32t; i32t ] [ i32t ]             // 2: (i32,i32)->i32
              funcType [ i32t; i32t; i32t ] []             // 3: (i32,i32,i32)->()
              funcType [ i32t; i32t ] [] ]                 // 4: (i32,i32)->()
            [ impFunc "r" "new" 0                          // fn 0
              impFunc "r" "rep" 0                          // fn 1
              impFunc "r" "drop" 1                         // fn 2
              impFunc "c" "take_list" 2                    // fn 3
              impFunc "c" "make_list" 3                    // fn 4
              impFunc "c" "take_opt" 2                     // fn 5
              impFunc "c" "make_opt" 3                     // fn 6
              impFunc "c" "take_res" 2                     // fn 7
              impFunc "c" "make_res" 3                     // fn 8
              impFunc "m" "load32" 0                       // fn 9
              impFunc "m" "store32" 4                      // fn 10
              impFunc "m" "load8" 0 ]                      // fn 11
            [ 2; 2; 2; 2; 2; 2; 2; 2; 0; 0 ] 0 0
            [ expFunc "call_take_list" 12
              expFunc "call_make_list" 13
              expFunc "call_take_opt_some" 14
              expFunc "call_take_opt_none" 15
              expFunc "call_make_opt" 16
              expFunc "call_take_res_ok" 17
              expFunc "call_take_res_err" 18
              expFunc "call_make_res" 19
              expFunc "call_take_list_dup" 20
              expFunc "make_one" 21 ]
            [ // fn 12: call_take_list(a, b) -> writes [new(a), new(b)] at mem 256, 260 via m.store32
              codeBody [] (cat [
                  opI32Const 256; opLocalGet 0; opCall 0; opCall 10
                  opI32Const 260; opLocalGet 1; opCall 0; opCall 10
                  opI32Const 256; opI32Const 2; opCall 3
              ])
              // fn 13: call_make_list(a, b) -> c.make_list(a, b, retptr=288); reads [h0, h1], sums reps, drops both
              codeBody [ (4, i32t) ] (cat [ // 2=ptr, 3=h0, 4=h1, 5=sum
                  opLocalGet 0; opLocalGet 1; opI32Const 288; opCall 4
                  opI32Const 288; opCall 9; opLocalSet 2
                  opLocalGet 2; opCall 9; opLocalTee 3; opCall 1
                  opLocalGet 2; opI32Const 4; opI32Add; opCall 9; opLocalTee 4; opCall 1
                  opI32Add; opLocalSet 5
                  opLocalGet 3; opCall 2
                  opLocalGet 4; opCall 2
                  opLocalGet 5
              ])
              // fn 14: call_take_opt_some(a, _)
              codeBody [] (cat [ opI32Const 1; opLocalGet 0; opCall 0; opCall 5 ])
              // fn 15: call_take_opt_none(_, _)
              codeBody [] (cat [ opI32Const 0; opI32Const 0; opCall 5 ])
              // fn 16: call_make_opt(flag, rep) -> retptr=320; if tag=0 returns 0 else rep(h)&drop(h)
              codeBody [ (2, i32t) ] (cat [ // 2=h, 3=rv
                  opLocalGet 0; opLocalGet 1; opI32Const 320; opCall 6
                  opI32Const 320; opCall 11; [| 0x45uy |]
                  [| 0x04uy; 0x7Fuy |]
                  opI32Const 0
                  [| 0x05uy |]
                  opI32Const 324; opCall 9; opLocalTee 2
                  opCall 1; opLocalSet 3
                  opLocalGet 2; opCall 2
                  opLocalGet 3
                  opEnd
              ])
              // fn 17: call_take_res_ok(a, _)
              codeBody [] (cat [ opI32Const 0; opLocalGet 0; opCall 0; opCall 7 ])
              // fn 18: call_take_res_err(code, _)
              codeBody [] (cat [ opI32Const 1; opLocalGet 0; opCall 7 ])
              // fn 19: call_make_res(is_err, v) -> retptr=352; if tag=0 rep(h)&drop(h) else 20000+v
              codeBody [ (2, i32t) ] (cat [
                  opLocalGet 0; opLocalGet 1; opI32Const 352; opCall 8
                  opI32Const 352; opCall 11; [| 0x45uy |]
                  [| 0x04uy; 0x7Fuy |]
                  opI32Const 356; opCall 9; opLocalTee 2
                  opCall 1; opLocalSet 3
                  opLocalGet 2; opCall 2
                  opLocalGet 3
                  [| 0x05uy |]
                  opI32Const 20000; opI32Const 356; opCall 9; opI32Add
                  opEnd
              ])
              // fn 20: call_take_list_dup(a) -> writes [h, h] to mem 384, expects Err BadF
              codeBody [ (1, i32t) ] (cat [
                  opLocalGet 0; opCall 0; opLocalSet 1
                  opI32Const 384; opLocalGet 1; opCall 10
                  opI32Const 388; opLocalGet 1; opCall 10
                  opI32Const 384; opI32Const 2; opCall 3
              ])
              // fn 21: make_one(rep) -> own<R>
              codeBody [] (cat [ opLocalGet 0; opCall 0 ]) ]
            []

    let compoundParent =
        buildComponent [
            compCoreModSec dtorMemModW6                                            // coreMod 0
            compCoreModSec callerCompoundMod                                       // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]                       // coreInst 0
            compAliasSec [
                compAliasCoreExport 0x02uy 0 "memory"                              // coreMem 0
                compAliasCoreExport 0x00uy 0 "cabi_realloc"                        // coreFunc 0
                compAliasCoreExport 0x00uy 0 "dtor"                                // coreFunc 1
                compAliasCoreExport 0x00uy 0 "dtor_count"                          // coreFunc 2
                compAliasCoreExport 0x00uy 0 "dtor_val"                            // coreFunc 3
                compAliasCoreExport 0x00uy 0 "load32"                              // coreFunc 4
                compAliasCoreExport 0x00uy 0 "store32"                             // coreFunc 5
                compAliasCoreExport 0x00uy 0 "load8"                               // coreFunc 6
            ]
            compTypeSec [
                compTypeResource i32t (Some 1)                                     // type 0: R
                [| 0x69uy; 0x00uy |]                                               // type 1: own<R>
                [| 0x70uy; 0x01uy |]                                               // type 2: list<own<R>>
                [| 0x6Buy; 0x01uy |]                                               // type 3: option<own<R>>
                [| 0x6Auy; 0x01uy; 0x01uy; 0x01uy; 0x79uy |]                       // type 4: result<own<R>, u32>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "r"; [| 0x79uy; 0x00uy; 0x01uy |] ] // type 5: (u32)->own<R>
            ]
            compCanonSec [
                compCanonResourceNew 0                                             // coreFunc 7
                compCanonResourceRep 0                                             // coreFunc 8
                compCanonResourceDrop 0                                            // coreFunc 9
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("new", 0x00uy, 7)
                    ("rep", 0x00uy, 8)
                    ("drop", 0x00uy, 9)
                ]                                                                  // coreInst 1 (r)
                compCoreInstFromExports [
                    ("load32", 0x00uy, 4)
                    ("store32", 0x00uy, 5)
                    ("load8", 0x00uy, 6)
                ]                                                                  // coreInst 2 (m)
            ]
            (0x04uy, compoundChild)                                                // nestedComp 0
            compInstSec [
                compInstInstantiate 0 [ ("r", 0x03uy, None, 0) ]                   // compInst 0: C
            ]
            compAliasSec [
                compAliasExport 0x01uy 0 "take-list"                               // compFunc 0
                compAliasExport 0x01uy 0 "make-list"                               // compFunc 1
                compAliasExport 0x01uy 0 "take-opt"                                // compFunc 2
                compAliasExport 0x01uy 0 "make-opt"                                // compFunc 3
                compAliasExport 0x01uy 0 "take-res"                                // compFunc 4
                compAliasExport 0x01uy 0 "make-res"                                // compFunc 5
                compAliasExport 0x01uy 0 "make-bad-opt"                            // compFunc 6
            ]
            compCanonSec [
                compCanonLower 0 [ compCanonOptMem 0 ]                             // coreFunc 10: take_list
                compCanonLower 1 [ compCanonOptMem 0; compCanonOptRealloc 0 ]      // coreFunc 11: make_list
                compCanonLower 2 []                                                // coreFunc 12: take_opt
                compCanonLower 3 [ compCanonOptMem 0 ]                             // coreFunc 13: make_opt
                compCanonLower 4 []                                                // coreFunc 14: take_res
                compCanonLower 5 [ compCanonOptMem 0 ]                             // coreFunc 15: make_res
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("take_list", 0x00uy, 10)
                    ("make_list", 0x00uy, 11)
                    ("take_opt", 0x00uy, 12)
                    ("make_opt", 0x00uy, 13)
                    ("take_res", 0x00uy, 14)
                    ("make_res", 0x00uy, 15)
                ]                                                                  // coreInst 3 (c)
            ]
            compCoreInstSec [
                compCoreInstInstantiate 1 [ ("r", 1); ("c", 3); ("m", 2) ]         // coreInst 4 (caller)
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 4 "call_take_list"                      // coreFunc 16
                compAliasCoreExport 0x00uy 4 "call_make_list"                      // coreFunc 17
                compAliasCoreExport 0x00uy 4 "call_take_opt_some"                  // coreFunc 18
                compAliasCoreExport 0x00uy 4 "call_take_opt_none"                  // coreFunc 19
                compAliasCoreExport 0x00uy 4 "call_make_opt"                       // coreFunc 20
                compAliasCoreExport 0x00uy 4 "call_take_res_ok"                    // coreFunc 21
                compAliasCoreExport 0x00uy 4 "call_take_res_err"                   // coreFunc 22
                compAliasCoreExport 0x00uy 4 "call_make_res"                       // coreFunc 23
                compAliasCoreExport 0x00uy 4 "call_take_list_dup"                  // coreFunc 24
                compAliasCoreExport 0x00uy 4 "make_one"                            // coreFunc 25
            ]
            compCanonSec [
                compCanonLift 25 [] 5                                              // compFunc 7: host make-one
            ]
            compExportSec [
                compExport false "c" 0x05uy 0
                compExport false "make-one" 0x01uy 7
                compExportCoreFunc "call_take_list" 16
                compExportCoreFunc "call_make_list" 17
                compExportCoreFunc "call_take_opt_some" 18
                compExportCoreFunc "call_take_opt_none" 19
                compExportCoreFunc "call_make_opt" 20
                compExportCoreFunc "call_take_res_ok" 21
                compExportCoreFunc "call_take_res_err" 22
                compExportCoreFunc "call_make_res" 23
                compExportCoreFunc "call_take_list_dup" 24
                compExportCoreFunc "dtor_count" 2
                compExportCoreFunc "dtor_val" 3
            ]
        ]

    let hCmp = createHost emptyCapabilities
    match instantiateComponent hCmp compoundParent 100000 1 with
    | Err e -> check (sprintf "w6-cmp-inst (%A)" e) false
    | Ok lc ->
        let dtorCount () = match callComponentExport lc "dtor_count" [||] 10000 with Ok r -> int r.ReturnValue | _ -> -1
        let dtorVal i = match callComponentExport lc "dtor_val" [| int64 i |] 10000 with Ok r -> int r.ReturnValue | _ -> -1
        // 1. Cross-component list<own<R>> param across TypedBridge
        check "w6-bridge-list-own-param" (
            (match callComponentExport lc "call_take_list" [| 100L; 200L |] 50000 with Ok r -> r.ReturnValue = 300L | _ -> false)
            && activeGuestResourceCount hCmp = 0
            && dtorCount () = 2
            && dtorVal 0 = 100 && dtorVal 1 = 200)
        // 2. Duplicate handle in list<own<R>> fails closed with Err BadF and atomically rolls back transfer
        let oParentCmp = componentOwnerId lc
        let oChildCmp = match componentInstanceOwnerId lc "c" with Ok o -> o | Err _ -> -1
        check "w6-bridge-list-own-dup-reject-atomic" (
            (match callComponentExport lc "call_take_list_dup" [| 99L |] 50000 with Err BadF -> true | _ -> false)
            && activeOwnedResourceCount hCmp oParentCmp = 1
            && activeOwnedResourceCount hCmp oChildCmp = 0
            && dtorCount () = 2)
        // Drop the rolled-back parent handle cleanly so subsequent checks start from 0 live handles
        let mutable dupH = 0
        let mutable dupRt = 0
        for rt = 1 to 16 do
            for hh = 1 to 64 do
                if dupH = 0 && (match guestResourceRep hCmp oParentCmp rt hh with Ok 99L -> true | _ -> false) then
                    dupH <- hh; dupRt <- rt
        check "w6-bridge-list-own-dup-rollback-droppable" (
            dupH > 0 && guestResourceDrop hCmp oParentCmp dupRt dupH = Ok ()
            && activeGuestResourceCount hCmp = 0 && dtorCount () = 3 && dtorVal 2 = 99)
        // 3. Cross-component list<own<R>> indirect retptr result across TypedBridge
        check "w6-bridge-list-own-retptr" (
            (match callComponentExport lc "call_make_list" [| 300L; 400L |] 50000 with Ok r -> r.ReturnValue = 700L | _ -> false)
            && activeGuestResourceCount hCmp = 0
            && dtorCount () = 5
            && dtorVal 3 = 300 && dtorVal 4 = 400)
        // 4. Cross-component option<own<R>> flat param (Some + None) across TypedBridge
        check "w6-bridge-opt-own-param-some" (
            (match callComponentExport lc "call_take_opt_some" [| 501L; 0L |] 50000 with Ok r -> r.ReturnValue = 501L | _ -> false)
            && activeGuestResourceCount hCmp = 0
            && dtorCount () = 6 && dtorVal 5 = 501)
        check "w6-bridge-opt-own-param-none" (
            (match callComponentExport lc "call_take_opt_none" [| 0L; 0L |] 50000 with Ok r -> r.ReturnValue = 0L | _ -> false)
            && activeGuestResourceCount hCmp = 0
            && dtorCount () = 6)
        // 5. Cross-component option<own<R>> indirect retptr result (Some + None) across TypedBridge
        check "w6-bridge-opt-own-retptr-some" (
            (match callComponentExport lc "call_make_opt" [| 1L; 601L |] 50000 with Ok r -> r.ReturnValue = 601L | _ -> false)
            && activeGuestResourceCount hCmp = 0
            && dtorCount () = 7 && dtorVal 6 = 601)
        check "w6-bridge-opt-own-retptr-none" (
            (match callComponentExport lc "call_make_opt" [| 0L; 602L |] 50000 with Ok r -> r.ReturnValue = 0L | _ -> false)
            && activeGuestResourceCount hCmp = 0
            && dtorCount () = 7)
        // 6. Cross-component result<own<R>, u32> flat param (Ok + Err) across TypedBridge
        check "w6-bridge-res-own-param-ok" (
            (match callComponentExport lc "call_take_res_ok" [| 701L; 0L |] 50000 with Ok r -> r.ReturnValue = 701L | _ -> false)
            && activeGuestResourceCount hCmp = 0
            && dtorCount () = 8 && dtorVal 7 = 701)
        check "w6-bridge-res-own-param-err" (
            (match callComponentExport lc "call_take_res_err" [| 42L; 0L |] 50000 with Ok r -> r.ReturnValue = 10042L | _ -> false)
            && activeGuestResourceCount hCmp = 0
            && dtorCount () = 8)
        // 7. Cross-component result<own<R>, u32> indirect retptr result (Ok + Err) across TypedBridge
        check "w6-bridge-res-own-retptr-ok" (
            (match callComponentExport lc "call_make_res" [| 0L; 801L |] 50000 with Ok r -> r.ReturnValue = 801L | _ -> false)
            && activeGuestResourceCount hCmp = 0
            && dtorCount () = 9 && dtorVal 8 = 801)
        check "w6-bridge-res-own-retptr-err" (
            (match callComponentExport lc "call_make_res" [| 1L; 55L |] 50000 with Ok r -> r.ReturnValue = 20055L | _ -> false)
            && activeGuestResourceCount hCmp = 0
            && dtorCount () = 9)
        // 8. Host <-> Child direct typed compound calls (list / option / result) + invalid option tag rejection
        let hh1 = match callComponentExportTyped lc "make-one" [| CValU32 91u |] 10000 with Ok (Some (CValOwn h)) -> h | _ -> -1
        let hh2 = match callComponentExportTyped lc "make-one" [| CValU32 92u |] 10000 with Ok (Some (CValOwn h)) -> h | _ -> -1
        check "w6-host-list-own-param" (
            hh1 > 0 && hh2 > 0
            && callComponentInstanceExportTyped lc "c" "take-list" [| CValList [| CValOwn hh1; CValOwn hh2 |] |] 50000 = Ok (Some (CValU32 183u))
            && dtorCount () = 11)
        check "w6-host-list-own-empty" (
            callComponentInstanceExportTyped lc "c" "take-list" [| CValList [||] |] 20000 = Ok (Some (CValU32 0u)))
        let hListRes = callComponentInstanceExportTyped lc "c" "make-list" [| CValU32 11u; CValU32 22u |] 50000
        check "w6-host-list-own-retptr" (
            match hListRes with
            | Ok (Some (CValList [| CValOwn a; CValOwn b |])) ->
                callComponentInstanceExportTyped lc "c" "take-list" [| CValList [| CValOwn a; CValOwn b |] |] 50000 = Ok (Some (CValU32 33u))
                && dtorCount () = 13
            | _ -> false)
        check "w6-host-opt-own-retptr-and-param" (
            match callComponentInstanceExportTyped lc "c" "make-opt" [| CValU32 1u; CValU32 333u |] 20000 with
            | Ok (Some (CValOption (Some (CValOwn a)))) ->
                callComponentInstanceExportTyped lc "c" "take-opt" [| CValOption (Some (CValOwn a)) |] 20000 = Ok (Some (CValU32 333u))
                && callComponentInstanceExportTyped lc "c" "make-opt" [| CValU32 0u; CValU32 0u |] 20000 = Ok (Some (CValOption None))
                && callComponentInstanceExportTyped lc "c" "take-opt" [| CValOption None |] 20000 = Ok (Some (CValU32 0u))
                && dtorCount () = 14
            | _ -> false)
        check "w6-host-res-own-retptr-and-param" (
            match callComponentInstanceExportTyped lc "c" "make-res" [| CValU32 0u; CValU32 444u |] 20000 with
            | Ok (Some (CValResultOk (Some (CValOwn a)))) ->
                callComponentInstanceExportTyped lc "c" "take-res" [| CValResultOk (Some (CValOwn a)) |] 20000 = Ok (Some (CValU32 444u))
                && callComponentInstanceExportTyped lc "c" "make-res" [| CValU32 1u; CValU32 77u |] 20000 = Ok (Some (CValResultErr (Some (CValU32 77u))))
                && callComponentInstanceExportTyped lc "c" "take-res" [| CValResultErr (Some (CValU32 77u)) |] 20000 = Ok (Some (CValU32 10077u))
                && dtorCount () = 15
            | _ -> false)
        check "w6-host-opt-invalid-tag-reject" (
            callComponentInstanceExportTyped lc "c" "make-bad-opt" [| CValU32 0u; CValU32 0u |] 20000 = Err Inval)

    // --- C. Multi-hop re-borrowing (A -> B -> C where C traps / tries drop / revokes) ---
    let leafC =
        let modC =
            buildWasm
                [ funcType [ i32t ] [ i32t ] ]
                [ impFunc "r" "rep" 0; impFunc "cb" "try_drop" 0 ]
                [ 0; 0; 0 ] 0 0
                [ expFunc "leaf" 2; expFunc "leaf_trap" 3; expFunc "leaf_try_drop" 4 ]
                [ codeBody [] (cat [ opLocalGet 0; opCall 0 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 0; opI32Const 0; opI32DivS ])
                  codeBody [] (cat [ opLocalGet 0; opCall 1 ]) ]
                []
        buildComponent [
            compImportSec [ cat [ compName false "r"; [| 0x03uy; 0x01uy |] ] ] // type 0: R
            compTypeSec [
                [| 0x68uy; 0x00uy |]                                           // type 1: borrow<R>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "h"; [| 0x01uy; 0x00uy; 0x79uy |] ] // type 2: (borrow<R>)->u32
            ]
            compImportSec [ compImportFunc false "try-drop" 2 ]                // compFunc 0
            compCanonSec [ compCanonResourceRep 0; compCanonLower 0 [] ]       // coreFunc 0, 1
            compCoreInstSec [
                compCoreInstFromExports [ ("rep", 0x00uy, 0) ]                 // coreInst 0
                compCoreInstFromExports [ ("try_drop", 0x00uy, 1) ]            // coreInst 1
            ]
            compCoreModSec modC
            compCoreInstSec [ compCoreInstInstantiate 0 [ ("r", 0); ("cb", 1) ] ] // coreInst 2
            compAliasSec [
                compAliasCoreExport 0x00uy 2 "leaf"                            // coreFunc 2
                compAliasCoreExport 0x00uy 2 "leaf_trap"                       // coreFunc 3
                compAliasCoreExport 0x00uy 2 "leaf_try_drop"                   // coreFunc 4
            ]
            compCanonSec [
                compCanonLift 2 [] 2                                           // compFunc 1
                compCanonLift 3 [] 2                                           // compFunc 2
                compCanonLift 4 [] 2                                           // compFunc 3
            ]
            compExportSec [
                compExport false "leaf" 0x01uy 1
                compExport false "leaf-trap" 0x01uy 2
                compExport false "leaf-try-drop" 0x01uy 3
            ]
        ]

    let midB =
        let modB =
            buildWasm
                [ funcType [ i32t ] [ i32t ] ]
                [ impFunc "c" "leaf" 0; impFunc "c" "leaf_trap" 0; impFunc "c" "leaf_try_drop" 0 ]
                [ 0; 0; 0 ] 0 0
                [ expFunc "hop" 3; expFunc "hop_trap" 4; expFunc "hop_try_drop" 5 ]
                [ codeBody [] (cat [ opLocalGet 0; opCall 0 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 1 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 2 ]) ]
                []
        buildComponent [
            compImportSec [ cat [ compName false "r"; [| 0x03uy; 0x01uy |] ] ] // type 0: R
            compTypeSec [
                [| 0x68uy; 0x00uy |]                                           // type 1: borrow<R>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "h"; [| 0x01uy; 0x00uy; 0x79uy |] ] // type 2: (borrow<R>)->u32
            ]
            compImportSec [
                compImportFunc false "leaf" 2                                  // compFunc 0
                compImportFunc false "leaf-trap" 2                             // compFunc 1
                compImportFunc false "leaf-try-drop" 2                         // compFunc 2
            ]
            compCanonSec [
                compCanonLower 0 []                                            // coreFunc 0
                compCanonLower 1 []                                            // coreFunc 1
                compCanonLower 2 []                                            // coreFunc 2
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("leaf", 0x00uy, 0)
                    ("leaf_trap", 0x00uy, 1)
                    ("leaf_try_drop", 0x00uy, 2)
                ]                                                              // coreInst 0
            ]
            compCoreModSec modB
            compCoreInstSec [ compCoreInstInstantiate 0 [ ("c", 0) ] ]         // coreInst 1
            compAliasSec [
                compAliasCoreExport 0x00uy 1 "hop"                             // coreFunc 3
                compAliasCoreExport 0x00uy 1 "hop_trap"                        // coreFunc 4
                compAliasCoreExport 0x00uy 1 "hop_try_drop"                    // coreFunc 5
            ]
            compCanonSec [
                compCanonLift 3 [] 2                                           // compFunc 3
                compCanonLift 4 [] 2                                           // compFunc 4
                compCanonLift 5 [] 2                                           // compFunc 5
            ]
            compExportSec [
                compExport false "hop" 0x01uy 3
                compExport false "hop-trap" 0x01uy 4
                compExport false "hop-try-drop" 0x01uy 5
            ]
        ]

    let dtorModA =
        buildWasm
            [ funcType [ i32t ] []; funcType [] [ i32t ]; funcType [ i32t ] [ i32t ] ]
            []
            [ 0; 1; 2; 0; 1 ] 1 1
            [ expMem "memory" 0
              expFunc "dtor" 0
              expFunc "dtor_count" 1
              expFunc "dtor_val" 2
              expFunc "save_h" 3
              expFunc "load_h" 4 ]
            [ codeBody [ (1, i32t) ] (cat [
                  opI32Const 0; opI32Load 0; opLocalSet 1
                  opI32Const 4; opLocalGet 1; opI32Const 4; [| 0x6Cuy |]; opI32Add
                  opLocalGet 0; opI32Store 0
                  opI32Const 0; opLocalGet 1; opI32Const 1; opI32Add; opI32Store 0
              ])
              codeBody [] (cat [ opI32Const 0; opI32Load 0 ])
              codeBody [] (cat [ opI32Const 4; opLocalGet 0; opI32Const 4; [| 0x6Cuy |]; opI32Add; opI32Load 0 ])
              codeBody [] (cat [ opI32Const 256; opLocalGet 0; opI32Store 0 ])
              codeBody [] (cat [ opI32Const 256; opI32Load 0 ]) ]
            []
    let dropSavedModA =
        buildWasm
            [ funcType [ i32t ] [ i32t ]; funcType [] [ i32t ]; funcType [ i32t ] [] ]
            [ impFunc "mem" "load_h" 1; impFunc "r" "drop" 2 ]
            [ 0 ] 0 0
            [ expFunc "try_drop" 2 ]
            [ codeBody [] (cat [ opCall 0; opCall 1; opI32Const 0 ]) ]
            []
    let callerModA =
        buildWasm
            [ funcType [ i32t ] [ i32t ]; funcType [ i32t ] [] ]
            [ impFunc "r" "new" 0
              impFunc "r" "drop" 1
              impFunc "b" "hop" 0
              impFunc "b" "hop_trap" 0
              impFunc "b" "hop_try_drop" 0
              impFunc "mem" "save_h" 1 ]
            [ 0; 0; 0; 0; 0 ] 0 0
            [ expFunc "run_ok" 6
              expFunc "run_trap" 7
              expFunc "run_busy_deep" 8
              expFunc "make_raw" 9
              expFunc "drop_raw" 10 ]
            [ codeBody [ (2, i32t) ] (cat [
                  opLocalGet 0; opCall 0; opLocalSet 1
                  opLocalGet 1; opCall 2; opLocalSet 2
                  opLocalGet 1; opCall 1
                  opLocalGet 2
              ])
              codeBody [ (1, i32t) ] (cat [
                  opLocalGet 0; opCall 0; opLocalTee 1
                  opCall 5
                  opLocalGet 1; opCall 3
              ])
              codeBody [ (1, i32t) ] (cat [
                  opLocalGet 0; opCall 0; opLocalTee 1
                  opCall 5
                  opLocalGet 1; opCall 4
              ])
              codeBody [] (cat [ opLocalGet 0; opCall 0 ])
              codeBody [] (cat [ opLocalGet 0; opCall 1; opI32Const 0 ]) ]
            []

    let multiHopComp =
        buildComponent [
            compCoreModSec dtorModA                                            // coreMod 0
            compCoreModSec dropSavedModA                                       // coreMod 1
            compCoreModSec callerModA                                          // coreMod 2
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]                   // coreInst 0
            compAliasSec [
                compAliasCoreExport 0x00uy 0 "dtor"                            // coreFunc 0
                compAliasCoreExport 0x00uy 0 "dtor_count"                      // coreFunc 1
                compAliasCoreExport 0x00uy 0 "dtor_val"                        // coreFunc 2
                compAliasCoreExport 0x00uy 0 "save_h"                          // coreFunc 3
                compAliasCoreExport 0x00uy 0 "load_h"                          // coreFunc 4
            ]
            compTypeSec [
                compTypeResource i32t (Some 0)                                 // type 0: R
                [| 0x68uy; 0x00uy |]                                           // type 1: borrow<R>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "h"; [| 0x01uy; 0x00uy; 0x79uy |] ] // type 2: (borrow<R>)->u32
            ]
            compCanonSec [
                compCanonResourceNew 0                                         // coreFunc 5
                compCanonResourceDrop 0                                        // coreFunc 6
            ]
            compCoreInstSec [
                compCoreInstFromExports [ ("load_h", 0x00uy, 4) ]              // coreInst 1
                compCoreInstFromExports [ ("new", 0x00uy, 5); ("drop", 0x00uy, 6) ] // coreInst 2
                compCoreInstFromExports [ ("save_h", 0x00uy, 3) ]              // coreInst 3
            ]
            compCoreInstSec [
                compCoreInstInstantiate 1 [ ("mem", 1); ("r", 2) ]             // coreInst 4 (dropSavedModA)
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 4 "try_drop"                        // coreFunc 7
            ]
            compCanonSec [
                compCanonLift 7 [] 2                                           // compFunc 0: try-drop
            ]
            (0x04uy, leafC)                                                    // nestedComp 0: C
            (0x04uy, midB)                                                     // nestedComp 1: B
            compInstSec [
                compInstInstantiate 0 [ ("r", 0x03uy, None, 0); ("try-drop", 0x01uy, None, 0) ] // compInst 0: C
            ]
            compAliasSec [
                compAliasExport 0x01uy 0 "leaf"                                // compFunc 1
                compAliasExport 0x01uy 0 "leaf-trap"                           // compFunc 2
                compAliasExport 0x01uy 0 "leaf-try-drop"                       // compFunc 3
            ]
            compInstSec [
                compInstInstantiate 1 [
                    ("r", 0x03uy, None, 0)
                    ("leaf", 0x01uy, None, 1)
                    ("leaf-trap", 0x01uy, None, 2)
                    ("leaf-try-drop", 0x01uy, None, 3)
                ]                                                              // compInst 1: B
            ]
            compAliasSec [
                compAliasExport 0x01uy 1 "hop"                                 // compFunc 4
                compAliasExport 0x01uy 1 "hop-trap"                            // compFunc 5
                compAliasExport 0x01uy 1 "hop-try-drop"                        // compFunc 6
            ]
            compCanonSec [
                compCanonLower 4 []                                            // coreFunc 8
                compCanonLower 5 []                                            // coreFunc 9
                compCanonLower 6 []                                            // coreFunc 10
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("hop", 0x00uy, 8)
                    ("hop_trap", 0x00uy, 9)
                    ("hop_try_drop", 0x00uy, 10)
                ]                                                              // coreInst 5 (b)
            ]
            compCoreInstSec [
                compCoreInstInstantiate 2 [ ("r", 2); ("b", 5); ("mem", 3) ]   // coreInst 6 (callerModA)
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 6 "run_ok"                          // coreFunc 11
                compAliasCoreExport 0x00uy 6 "run_trap"                        // coreFunc 12
                compAliasCoreExport 0x00uy 6 "run_busy_deep"                   // coreFunc 13
                compAliasCoreExport 0x00uy 6 "make_raw"                        // coreFunc 14
                compAliasCoreExport 0x00uy 6 "drop_raw"                        // coreFunc 15
            ]
            compExportSec [
                compExport false "c" 0x05uy 0
                compExport false "b" 0x05uy 1
                compExportCoreFunc "run_ok" 11
                compExportCoreFunc "run_trap" 12
                compExportCoreFunc "run_busy_deep" 13
                compExportCoreFunc "make_raw" 14
                compExportCoreFunc "drop_raw" 15
                compExportCoreFunc "saved_h" 4
                compExportCoreFunc "dtor_count" 1
                compExportCoreFunc "dtor_val" 2
            ]
        ]

    let hHop = createHost emptyCapabilities
    match instantiateComponent hHop multiHopComp 100000 1 with
    | Err e -> check (sprintf "w6-hop-inst (%A)" e) false
    | Ok lc ->
        let oA = componentOwnerId lc
        let oC = match componentInstanceOwnerId lc "c" with Ok o -> o | Err _ -> -1
        let oB = match componentInstanceOwnerId lc "b" with Ok o -> o | Err _ -> -1
        check "w6-hop-distinct-owners" (oA > 0 && oC > oA && oB > oC)
        // 1. A -> B -> C normal return unwinds both borrows and drops A cleanly
        check "w6-hop-ok-and-drop" (
            (match callComponentExport lc "run_ok" [| 1357L |] 30000 with Ok r -> r.ReturnValue = 1357L | _ -> false)
            && activeGuestResourceCount hHop = 0
            && (match callComponentExport lc "dtor_count" [||] 10000 with Ok r -> r.ReturnValue = 1L | _ -> false)
            && (match callComponentExport lc "dtor_val" [| 0L |] 10000 with Ok r -> r.ReturnValue = 1357L | _ -> false))
        // 2. A -> B -> C where C TRAPS -> BOTH C and B borrows unwind cleanly -> A.LendCount = 0 -> A drops cleanly!
        let trapRes = callComponentExport lc "run_trap" [| 9090L |] 30000
        let hA1 = match callComponentExport lc "saved_h" [||] 10000 with Ok r -> int r.ReturnValue | _ -> -1
        check "w6-hop-trap-unwinds-both" (
            trapRes = Err Inval
            && hA1 > 0
            && activeGuestResourceCount hHop = 1
            && guestResourceBorrowCount hHop hA1 = Ok 0)
        check "w6-hop-drop-after-trap" (
            (match callComponentExport lc "drop_raw" [| int64 hA1 |] 10000 with Ok _ -> true | _ -> false)
            && activeGuestResourceCount hHop = 0
            && (match callComponentExport lc "dtor_count" [||] 10000 with Ok r -> r.ReturnValue = 2L | _ -> false)
            && (match callComponentExport lc "dtor_val" [| 1L |] 10000 with Ok r -> r.ReturnValue = 9090L | _ -> false))
        // 3. A -> B -> C -> A.try_drop_saved() returns Err Busy, unwinds both borrows cleanly, A drops afterward!
        let busyRes = callComponentExport lc "run_busy_deep" [| 7070L |] 30000
        let hA2 = match callComponentExport lc "saved_h" [||] 10000 with Ok r -> int r.ReturnValue | _ -> -1
        check "w6-hop-deep-busy-unwinds-both" (
            busyRes = Err Busy
            && hA2 > 0
            && activeGuestResourceCount hHop = 1
            && guestResourceBorrowCount hHop hA2 = Ok 0
            && (match callComponentExport lc "dtor_count" [||] 10000 with Ok r -> r.ReturnValue = 2L | _ -> false))
        check "w6-hop-drop-after-busy" (
            (match callComponentExport lc "drop_raw" [| int64 hA2 |] 10000 with Ok _ -> true | _ -> false)
            && activeGuestResourceCount hHop = 0
            && (match callComponentExport lc "dtor_count" [||] 10000 with Ok r -> r.ReturnValue = 3L | _ -> false)
            && (match callComponentExport lc "dtor_val" [| 2L |] 10000 with Ok r -> r.ReturnValue = 7070L | _ -> false))
        // 4. Direct multi-hop LendCount + cascading revoke (revoke C releases B's lend, revoke B releases A's lend)
        let hA3 = match callComponentExport lc "make_raw" [| 5555L |] 10000 with Ok r -> int r.ReturnValue | _ -> -1
        let rTypeA =
            let mutable found = 0
            for rt = 1 to 16 do
                if found = 0 && (match guestResourceRep hHop oA rt hA3 with Ok 5555L -> true | _ -> false) then
                    found <- rt
            found
        let hB3 = match guestResourceBorrowBegin hHop oA oB rTypeA hA3 with Ok x -> x | Err _ -> -1
        let hC3 = match guestResourceBorrowBegin hHop oB oC rTypeA hB3 with Ok x -> x | Err _ -> -1
        check "w6-hop-api-both-busy" (
            hB3 > 0 && hC3 > 0
            && guestResourceBorrowCount hHop hA3 = Ok 1
            && guestResourceBorrowCount hHop hB3 = Ok 1
            && guestResourceDrop hHop oA rTypeA hA3 = Err Busy
            && guestResourceDrop hHop oB rTypeA hB3 = Err Busy
            && guestResourceTransferOwn hHop oA oB rTypeA hA3 = Err Busy)
        check "w6-hop-revoke-c-unwinds-b-only" (
            revokeComponentInstance lc "c" = Ok ()
            && guestResourceBorrowCount hHop hC3 = Err BadF
            && guestResourceBorrowCount hHop hB3 = Ok 0
            && guestResourceBorrowCount hHop hA3 = Ok 1
            && guestResourceDrop hHop oA rTypeA hA3 = Err Busy)
        check "w6-hop-revoke-b-unwinds-a-and-drops" (
            revokeComponentInstance lc "b" = Ok ()
            && guestResourceBorrowCount hHop hB3 = Err BadF
            && guestResourceBorrowCount hHop hA3 = Ok 0
            && guestResourceDrop hHop oA rTypeA hA3 = Ok ()
            && activeGuestResourceCount hHop = 0)

// ============================================================================
// 24. Wave 7: Flat CabiVariant, Compound borrow<T> Rejection, Mixed-Width Padding
// ============================================================================

let testWave7 () =
    let opI32Eqz = [| 0x45uy |]
    let opI32Mul = [| 0x6Cuy |]
    let opI32Load8U (off: int) = cat [ [| 0x2Duy; 0x00uy |]; lebU32 (uint32 off) ]
    let lebI64 (v: int64) : byte[] = lebI32 (int v)
    let compExportCoreFunc (name: string) (idx: int) : byte[] =
        cat [ [| 0x00uy |]; wasmName name; [| 0x00uy; 0x00uy |]; lebU32 (uint32 idx); [| 0x00uy |] ]
    let compVariantType (cases: (string * byte[] option) list) : byte[] =
        let encCase (nm, ptOpt) =
            match ptOpt with
            | None -> cat [ wasmName nm; [| 0x00uy; 0x00uy |] ]
            | Some pt -> cat [ wasmName nm; [| 0x01uy |]; pt; [| 0x00uy |] ]
        cat ([ [| 0x71uy |]; lebU32 (uint32 cases.Length) ] @ (cases |> List.map encCase))
    let reallocBody =
        codeBody [ (1, i32t) ] (cat [
            opI32Const 0; opI32Load 0
            opLocalGet 2; opI32Const 1; opI32Sub; opI32Add
            opI32Const 0; opLocalGet 2; opI32Sub; [| 0x71uy |]
            opLocalTee 4
            opI32Const 0; opLocalGet 4; opLocalGet 3; opI32Add; opI32Store 0
            opLocalGet 4
        ])
    // Reusable memory + realloc + dtor module (mem[0] = bump ptr 512, mem[4] = dtor count)
    let memDtorModW7 =
        buildWasm
            [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ]                   // 0: cabi_realloc
              funcType [ i32t ] []                                           // 1: dtor
              funcType [] [ i32t ]                                           // 2: dtor_count
              funcType [ i32t ] [ i32t ]                                     // 3: load32
              funcType [ i32t; i32t ] []                                     // 4: store32
              funcType [ i32t ] [ i64t ]                                     // 5: load64
              funcType [ i32t; i64t ] []                                     // 6: store64
              funcType [ i32t; i32t ] [] ]                                   // 7: store8
            []
            [ 0; 1; 2; 3; 4; 5; 6; 7 ] 1 1
            [ expMem "memory" 0
              expFunc "cabi_realloc" 0
              expFunc "dtor" 1
              expFunc "dtor_count" 2
              expFunc "load32" 3
              expFunc "store32" 4
              expFunc "load64" 5
              expFunc "store64" 6
              expFunc "store8" 7 ]
            [ reallocBody
              codeBody [] (cat [ opI32Const 4; opI32Const 4; opI32Load 0; opI32Const 1; opI32Add; opI32Store 0 ])
              codeBody [] (cat [ opI32Const 4; opI32Load 0 ])
              codeBody [] (cat [ opLocalGet 0; opI32Load 0 ])
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opI32Store 0 ])
              codeBody [] (cat [ opLocalGet 0; [| 0x29uy; 0x03uy; 0x00uy |] ])
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; [| 0x37uy; 0x03uy; 0x00uy |] ])
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; [| 0x3Auy; 0x00uy; 0x00uy |] ]) ]
            [ dataSeg 0 [| 0x00uy; 0x02uy; 0x00uy; 0x00uy |] ] // mem[0] = 512

    // --- A. Direct unit checks of CabiVariant flat lowering/lifting & dirty-slot zeroing ---
    let mixedVar =
        CabiVariant [|
            { Name = "empty"; Payload = None }
            { Name = "num"; Payload = Some CabiU32 }
            { Name = "wide"; Payload = Some CabiU64 }
            { Name = "text"; Payload = Some CabiString }
            { Name = "f"; Payload = Some CabiF32 }
            { Name = "d"; Payload = Some CabiF64 }
        |]
    let memW7 = Array.zeroCreate<byte> 4096
    let bumpW7 = match createCabiBump 64 3072 memW7.Length with Ok b -> b | Err e -> failwith (sprintf "bumpW7: %A" e)
    let allocW7 = cabiAllocOfBump bumpW7
    let memViewW7 = Some (struct (memW7, memW7.Length))
    check "w7-flat-variant-type-width" (cabiFlatType mixedVar = Ok [| 0x7Fuy; 0x7Euy; 0x7Fuy |])

    let checkDirtyFlatVariant (label: string) (v: CabiVal) (expectedFlat: int64[]) =
        let out = Array.create 5 -1L
        match cabiLowerFlatValue (Some allocW7) memViewW7 mixedVar v out 0 with
        | Err e -> check (sprintf "%s-lower (%A)" label e) false
        | Ok nextPos ->
            let padOk =
                nextPos = 3
                && out.[3] = -1L && out.[4] = -1L
                && Array.forall2 (=) (Array.sub out 0 3) expectedFlat
            check (sprintf "%s-lower-pad" label) padOk
            match cabiLiftFlatValue memViewW7 mixedVar out 0 with
            | Ok (struct (lv, liftPos)) ->
                check (sprintf "%s-lift" label) (liftPos = 3 && lv = v)
            | Err e -> check (sprintf "%s-lift (%A)" label e) false

    checkDirtyFlatVariant "w7-fv-empty" (CValVariant (0, None)) [| 0L; 0L; 0L |]
    checkDirtyFlatVariant "w7-fv-num" (CValVariant (1, Some (CValU32 0x12345678u))) [| 1L; 0x12345678L; 0L |]
    checkDirtyFlatVariant "w7-fv-wide" (CValVariant (2, Some (CValU64 0xFEDCBA9876543210UL))) [| 2L; int64 0xFEDCBA9876543210UL; 0L |]
    checkDirtyFlatVariant "w7-fv-f32-neg" (CValVariant (4, Some (CValF32 0xBFC00000u))) [| 4L; 0xBFC00000L; 0L |]
    checkDirtyFlatVariant "w7-fv-f64-neg" (CValVariant (5, Some (CValF64 0xFFF0000000000000UL))) [| 5L; int64 0xFFF0000000000000UL; 0L |]

    let strOut = Array.create 5 -1L
    check "w7-fv-string-roundtrip" (
        match cabiLowerFlatValue (Some allocW7) memViewW7 mixedVar (CValVariant (3, Some (CValString "w7-str"))) strOut 0 with
        | Ok 3 ->
            match cabiLiftFlatValue memViewW7 mixedVar strOut 0 with
            | Ok (struct (CValVariant (3, Some (CValString "w7-str")), 3)) -> strOut.[3] = -1L
            | _ -> false
        | _ -> false)

    let nanOut = Array.create 3 -1L
    check "w7-fv-nan-canon" (
        match cabiLowerFlatValue (Some allocW7) memViewW7 mixedVar (CValVariant (4, Some (CValF32 0x7FC01234u))) nanOut 0 with
        | Ok 3 when nanOut.[1] = 0x7FC00000L && nanOut.[2] = 0L ->
            let dirtyNan = [| 4L; 0xFFFF_FFFF_7F80_0001L; 999L |]
            cabiLiftFlatValue memViewW7 mixedVar dirtyNan 0 = Ok (struct (CValVariant (4, Some (CValF32 0x7FC00000u)), 3))
        | _ -> false)

    let optVar = CabiOption mixedVar
    let optOut = Array.create 6 -1L
    check "w7-fv-nested-opt-and-tail" (
        match cabiLowerFlatValue (Some allocW7) memViewW7 optVar (CValOption (Some (CValVariant (1, Some (CValU32 77u))))) optOut 0 with
        | Ok 4 ->
            match cabiLowerFlatValue (Some allocW7) memViewW7 CabiU32 (CValU32 999u) optOut 4 with
            | Ok 5 ->
                optOut.[0] = 1L && optOut.[1] = 1L && optOut.[2] = 77L && optOut.[3] = 0L && optOut.[4] = 999L
                && (match cabiLiftFlatValue memViewW7 optVar optOut 0 with
                    | Ok (struct (CValOption (Some (CValVariant (1, Some (CValU32 77u)))), 4)) ->
                        cabiLiftFlatValue memViewW7 CabiU32 optOut 4 = Ok (struct (CValU32 999u, 5))
                    | _ -> false)
            | _ -> false
        | _ -> false)

    check "w7-fv-reject-oob-disc-lift" (cabiLiftFlatValue memViewW7 mixedVar [| 6L; 0L; 0L |] 0 = Err Inval)
    check "w7-fv-reject-neg-disc-lift" (cabiLiftFlatValue memViewW7 mixedVar [| -1L; 0L; 0L |] 0 = Err Inval)
    check "w7-fv-reject-short-lift" (cabiLiftFlatValue memViewW7 mixedVar [| 0L; 0L |] 0 = Err Inval)
    check "w7-fv-reject-oob-disc-lower" (cabiLowerFlatValue (Some allocW7) memViewW7 mixedVar (CValVariant (6, None)) (Array.zeroCreate 3) 0 = Err Inval)
    check "w7-fv-reject-neg-disc-lower" (cabiLowerFlatValue (Some allocW7) memViewW7 mixedVar (CValVariant (-1, None)) (Array.zeroCreate 3) 0 = Err Inval)
    check "w7-fv-reject-payload-on-unit" (cabiLowerFlatValue (Some allocW7) memViewW7 mixedVar (CValVariant (0, Some (CValU32 1u))) (Array.zeroCreate 3) 0 = Err Inval)
    check "w7-fv-reject-missing-payload" (cabiLowerFlatValue (Some allocW7) memViewW7 mixedVar (CValVariant (1, None)) (Array.zeroCreate 3) 0 = Err Inval)
    check "w7-fv-reject-short-lower" (cabiLowerFlatValue (Some allocW7) memViewW7 mixedVar (CValVariant (0, None)) (Array.zeroCreate 2) 0 = Err Inval)

    // --- B. Variant carrying own<R> / borrow<R> / mixed-width payloads across TypedBridge ---
    // Note (W8): returning borrow<R> is rejected statically at link time (tested in testWave8),
    // so make_v uses vRetTypeDef (own/num/wide) while take_v keeps borrow<R> parameter coverage.
    let vTypeDef =
        compVariantType [ ("empty", None); ("own", Some [| 0x01uy |]); ("brw", Some [| 0x02uy |]); ("wide", Some [| 0x77uy |]) ]
    let vRetTypeDef =
        compVariantType [ ("empty", None); ("own", Some [| 0x01uy |]); ("num", Some [| 0x79uy |]); ("wide", Some [| 0x77uy |]) ]
    let vStrTypeDef =
        compVariantType [ ("none", None); ("code", Some [| 0x79uy |]); ("text", Some [| 0x73uy |]); ("own", Some [| 0x01uy |]) ]

    let varCalleeLogic =
        buildWasm
            [ funcType [ i32t ] []                                           // 0: drop
              funcType [ i32t ] [ i32t ]                                     // 1: new / rep
              funcType [ i32t; i32t; i32t; i32t ] [ i32t ]                   // 2: realloc
              funcType [ i32t; i64t ] [ i64t ]                               // 3: take_v
              funcType [ i32t; i64t ] [ i32t ]                               // 4: make_v -> retptr
              funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]                 // 5: take_vstr
            [ impFunc "r" "drop" 0; impFunc "r" "new" 1; impFunc "r" "rep" 1 ]
            [ 2; 3; 3; 4; 5 ] 1 1
            [ expMem "memory" 0
              expFunc "cabi_realloc" 3
              expFunc "take_v" 4
              expFunc "take_v_trap" 5
              expFunc "make_v" 6
              expFunc "take_vstr" 7 ]
            [ reallocBody
              codeBody [ (2, i32t); (1, i64t) ] (cat [
                  opLocalGet 0; opI32Eqz;
                  [| 0x04uy; 0x7Euy |];
                      opLocalGet 1; [| 0x42uy; 0x00uy; 0x52uy |];
                      [| 0x04uy; 0x40uy |]; [| 0x00uy |]; [| 0x0Buy |];
                      [| 0x42uy |]; lebI64 1111L;
                  [| 0x05uy |];
                  opLocalGet 0; opI32Const 1; [| 0x46uy |];
                  [| 0x04uy; 0x7Euy |];
                      opLocalGet 1; [| 0xA7uy |]; opLocalTee 2; opCall 2; opLocalSet 3;
                      opLocalGet 2; opCall 0;
                      opLocalGet 3; [| 0xADuy |];
                  [| 0x05uy |];
                  opLocalGet 0; opI32Const 2; [| 0x46uy |];
                  [| 0x04uy; 0x7Euy |];
                      opLocalGet 1; [| 0xA7uy |]; opCall 2; [| 0xADuy |];
                  [| 0x05uy |];
                      opLocalGet 1;
                  [| 0x0Buy; 0x0Buy; 0x0Buy |]
              ])
              codeBody [] [| 0x00uy |]
              codeBody [] (cat [
                  opI32Const 128; opLocalGet 0; [| 0x3Auy; 0x00uy; 0x00uy |];
                  opLocalGet 0; opI32Const 1; [| 0x46uy |];
                  [| 0x04uy; 0x40uy |];
                      opI32Const 128; opLocalGet 1; [| 0xA7uy |]; opCall 1; [| 0x36uy; 0x02uy; 0x08uy |];
                  [| 0x05uy |];
                  opLocalGet 0; opI32Const 2; [| 0x46uy |];
                  [| 0x04uy; 0x40uy |];
                      opI32Const 128; opLocalGet 1; [| 0xA7uy |]; [| 0x36uy; 0x02uy; 0x08uy |];
                  [| 0x05uy |];
                  opLocalGet 0; opI32Const 3; [| 0x46uy |];
                  [| 0x04uy; 0x40uy |];
                      opI32Const 128; opLocalGet 1; [| 0x37uy; 0x03uy; 0x08uy |];
                  [| 0x0Buy; 0x0Buy; 0x0Buy |];
                  opI32Const 128
              ])
              codeBody [ (1, i32t) ] (cat [
                  opLocalGet 0; opI32Eqz;
                  [| 0x04uy; 0x7Fuy |];
                      opLocalGet 1; opLocalGet 2; [| 0x72uy |];
                      [| 0x04uy; 0x40uy |]; [| 0x00uy |]; [| 0x0Buy |];
                      opLocalGet 3;
                  [| 0x05uy |];
                  opLocalGet 0; opI32Const 1; [| 0x46uy |];
                  [| 0x04uy; 0x7Fuy |];
                      opLocalGet 2;
                      [| 0x04uy; 0x40uy |]; [| 0x00uy |]; [| 0x0Buy |];
                      opLocalGet 1; opLocalGet 3; opI32Add;
                  [| 0x05uy |];
                  opLocalGet 0; opI32Const 2; [| 0x46uy |];
                  [| 0x04uy; 0x7Fuy |];
                      opLocalGet 1; opI32Load8U 0; opI32Const 100; opI32Mul;
                      opLocalGet 2; opI32Const 10; opI32Mul; opI32Add;
                      opLocalGet 3; opI32Add;
                  [| 0x05uy |];
                      opLocalGet 2;
                      [| 0x04uy; 0x40uy |]; [| 0x00uy |]; [| 0x0Buy |];
                      opLocalGet 1; opCall 2; opLocalSet 4;
                      opLocalGet 1; opCall 0;
                      opLocalGet 4; opLocalGet 3; opI32Add;
                  [| 0x0Buy; 0x0Buy; 0x0Buy |]
              ]) ]
            [ dataSeg 0 [| 0x00uy; 0x02uy; 0x00uy; 0x00uy |] ]

    let varCalleeNested =
        buildComponent [
            compImportSec [ cat [ compName false "r"; [| 0x03uy; 0x01uy |] ] ]     // type 0: R
            compCoreModSec varCalleeLogic                                           // coreMod 0
            compTypeSec [
                [| 0x69uy; 0x00uy |]                                                // type 1: own<R>
                [| 0x68uy; 0x00uy |]                                                // type 2: borrow<R>
                vTypeDef                                                            // type 3: v
                vStrTypeDef                                                         // type 4: vstr
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x03uy; 0x00uy; 0x77uy |] ] // type 5: (v)->u64
                vRetTypeDef                                                         // type 6: vret (no borrow)
                cat [ [| 0x40uy; 0x02uy |]; wasmName "x"; [| 0x04uy |]; wasmName "t"; [| 0x79uy; 0x00uy; 0x79uy |] ] // type 7: (vstr,u32)->u32
                cat [ [| 0x40uy; 0x02uy |]; wasmName "m"; [| 0x79uy |]; wasmName "x"; [| 0x77uy; 0x00uy; 0x06uy |] ] // type 8: (u32,u64)->vret
            ]
            compCanonSec [
                compCanonResourceNew 0                                              // coreFunc 0
                compCanonResourceDrop 0                                             // coreFunc 1
                compCanonResourceRep 0                                              // coreFunc 2
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("drop", 0x00uy, 1); ("new", 0x00uy, 0); ("rep", 0x00uy, 2)
                ]                                                                   // coreInst 0
                compCoreInstInstantiate 0 [ ("r", 0) ]                              // coreInst 1
            ]
            compAliasSec [
                compAliasCoreExport 0x02uy 1 "memory"                               // coreMem 0
                compAliasCoreExport 0x00uy 1 "cabi_realloc"                         // coreFunc 3
                compAliasCoreExport 0x00uy 1 "take_v"                               // coreFunc 4
                compAliasCoreExport 0x00uy 1 "take_v_trap"                          // coreFunc 5
                compAliasCoreExport 0x00uy 1 "make_v"                               // coreFunc 6
                compAliasCoreExport 0x00uy 1 "take_vstr"                            // coreFunc 7
            ]
            compCanonSec [
                compCanonLift 4 [] 5                                                // compFunc 0: take_v
                compCanonLift 5 [] 5                                                // compFunc 1: take_v_trap
                compCanonLift 6 [ compCanonOptMem 0 ] 8                             // compFunc 2: make_v
                compCanonLift 7 [ compCanonOptMem 0; compCanonOptRealloc 3 ] 7      // compFunc 3: take_vstr
            ]
            compExportSec [
                compExport false "take_v" 0x01uy 0
                compExport false "take_v_trap" 0x01uy 1
                compExport false "make_v" 0x01uy 2
                compExport false "take_vstr" 0x01uy 3
            ]
        ]

    let varCallerLogic =
        buildWasm
            [ funcType [ i32t ] []                                           // 0: drop
              funcType [ i32t ] [ i32t ]                                     // 1: new / rep
              funcType [ i32t; i64t ] [ i64t ]                               // 2: imp take_v
              funcType [ i32t; i64t; i32t ] []                               // 3: imp make_v
              funcType [ i32t; i32t; i32t; i32t ] [ i32t ]                   // 4: imp take_vstr
              funcType [ i32t ] [ i32t ]                                     // 5: load32
              funcType [ i32t; i32t ] []                                     // 6: store32
              funcType [ i32t ] [ i64t ]                                     // 7: load64
              funcType [ i32t; i32t ] []                                     // 8: store8
              funcType [ i32t; i64t ] [ i64t ]                               // 9: test_take_v / trap / make_v
              funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]                 // 10: test_take_vstr
            [ impFunc "r" "drop" 0; impFunc "r" "new" 1; impFunc "r" "rep" 1
              impFunc "b" "take_v" 2; impFunc "b" "take_v_trap" 2
              impFunc "b" "make_v" 3; impFunc "b" "take_vstr" 4
              impFunc "m" "load32" 5; impFunc "m" "store32" 6
              impFunc "m" "load64" 7; impFunc "m" "store8" 8 ]
            [ 9; 9; 9; 10 ] 0 0
            [ expFunc "test_take_v" 11
              expFunc "test_take_v_brw_trap" 12
              expFunc "test_make_v" 13
              expFunc "test_take_vstr" 14 ]
            [ codeBody [ (1, i32t); (1, i64t) ] (cat [
                  opLocalGet 0; opI32Eqz;
                  [| 0x04uy; 0x7Euy |];
                      opI32Const 0; [| 0x42uy |]; lebI64 999L; opCall 3;
                  [| 0x05uy |];
                  opLocalGet 0; opI32Const 1; [| 0x46uy |];
                  [| 0x04uy; 0x7Euy |];
                      opI32Const 1; opLocalGet 1; [| 0xA7uy |]; opCall 1; [| 0xADuy |]; opCall 3;
                  [| 0x05uy |];
                  opLocalGet 0; opI32Const 2; [| 0x46uy |];
                  [| 0x04uy; 0x7Euy |];
                      opLocalGet 1; [| 0xA7uy |]; opCall 1; opLocalSet 2;
                      opI32Const 2; opLocalGet 2; [| 0xADuy |]; opCall 3; opLocalSet 3;
                      opLocalGet 2; opCall 0;
                      opLocalGet 3;
                  [| 0x05uy |];
                      opLocalGet 0; opLocalGet 1; opCall 3;
                  [| 0x0Buy; 0x0Buy; 0x0Buy |]
              ])
              codeBody [ (1, i32t) ] (cat [
                  opLocalGet 1; [| 0xA7uy |]; opCall 1; opLocalTee 2;
                  opI32Const 2; opLocalGet 2; [| 0xADuy |]; opCall 4
              ])
              codeBody [ (1, i32t); (1, i64t) ] (cat [
                  opLocalGet 0; opLocalGet 1; opI32Const 32; opCall 5;
                  opLocalGet 0; opI32Const 1; [| 0x46uy |];
                  [| 0x04uy; 0x7Euy |];
                      opI32Const 40; opCall 7; opLocalTee 2; opCall 2; [| 0xADuy |]; opLocalSet 3;
                      opLocalGet 2; opCall 0;
                      opLocalGet 3;
                  [| 0x05uy |];
                      opI32Const 40; opCall 9;
                  [| 0x0Buy |]
              ])
              codeBody [] (cat [
                  opLocalGet 0; opI32Const 2; [| 0x46uy |];
                  [| 0x04uy; 0x7Fuy |];
                      opI32Const 64; opI32Const 104; opCall 10;
                      opI32Const 65; opI32Const 105; opCall 10;
                      opI32Const 2; opI32Const 64; opI32Const 2; opLocalGet 3; opCall 6;
                  [| 0x05uy |];
                  opLocalGet 0; opI32Const 3; [| 0x46uy |];
                  [| 0x04uy; 0x7Fuy |];
                      opI32Const 3; opLocalGet 1; opCall 1; opI32Const 0x7777; opLocalGet 3; opCall 6;
                  [| 0x05uy |];
                      opLocalGet 0; opLocalGet 1; opLocalGet 2; opLocalGet 3; opCall 6;
                  [| 0x0Buy; 0x0Buy |]
              ]) ]
            []

    let varRootComp =
        buildComponent [
            compCoreModSec memDtorModW7                                             // coreMod 0
            compCoreModSec varCallerLogic                                           // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]                        // coreInst 0
            compAliasSec [
                compAliasCoreExport 0x02uy 0 "memory"                               // coreMem 0
                compAliasCoreExport 0x00uy 0 "cabi_realloc"                         // coreFunc 0
                compAliasCoreExport 0x00uy 0 "dtor"                                 // coreFunc 1
                compAliasCoreExport 0x00uy 0 "dtor_count"                           // coreFunc 2
                compAliasCoreExport 0x00uy 0 "load32"                               // coreFunc 3
                compAliasCoreExport 0x00uy 0 "store32"                              // coreFunc 4
                compAliasCoreExport 0x00uy 0 "load64"                               // coreFunc 5
                compAliasCoreExport 0x00uy 0 "store8"                               // coreFunc 6
            ]
            compTypeSec [ compTypeResource i32t (Some 1) ]                          // type 0: R
            compCanonSec [
                compCanonResourceNew 0                                              // coreFunc 7
                compCanonResourceRep 0                                              // coreFunc 8
                compCanonResourceDrop 0                                             // coreFunc 9
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("new", 0x00uy, 7); ("rep", 0x00uy, 8); ("drop", 0x00uy, 9)
                ]                                                                   // coreInst 1 (r)
                compCoreInstFromExports [
                    ("load32", 0x00uy, 3); ("store32", 0x00uy, 4)
                    ("load64", 0x00uy, 5); ("store8", 0x00uy, 6)
                ]                                                                   // coreInst 2 (m)
            ]
            (0x04uy, varCalleeNested)                                               // nestedComp 0
            compInstSec [ compInstInstantiate 0 [ ("r", 0x03uy, None, 0) ] ]        // compInst 0 (b)
            compAliasSec [
                compAliasExport 0x01uy 0 "take_v"                                   // compFunc 0
                compAliasExport 0x01uy 0 "take_v_trap"                              // compFunc 1
                compAliasExport 0x01uy 0 "make_v"                                   // compFunc 2
                compAliasExport 0x01uy 0 "take_vstr"                                // compFunc 3
            ]
            compCanonSec [
                compCanonLower 0 []                                                 // coreFunc 10
                compCanonLower 1 []                                                 // coreFunc 11
                compCanonLower 2 [ compCanonOptMem 0 ]                              // coreFunc 12
                compCanonLower 3 [ compCanonOptMem 0; compCanonOptRealloc 0 ]       // coreFunc 13
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("take_v", 0x00uy, 10); ("take_v_trap", 0x00uy, 11)
                    ("make_v", 0x00uy, 12); ("take_vstr", 0x00uy, 13)
                ]                                                                   // coreInst 3 (b)
                compCoreInstInstantiate 1 [ ("r", 1); ("b", 3); ("m", 2) ]          // coreInst 4 (caller)
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 4 "test_take_v"                          // coreFunc 14
                compAliasCoreExport 0x00uy 4 "test_take_v_brw_trap"                 // coreFunc 15
                compAliasCoreExport 0x00uy 4 "test_make_v"                          // coreFunc 16
                compAliasCoreExport 0x00uy 4 "test_take_vstr"                       // coreFunc 17
            ]
            compExportSec [
                compExportCoreFunc "test_take_v" 14
                compExportCoreFunc "test_take_v_brw_trap" 15
                compExportCoreFunc "test_make_v" 16
                compExportCoreFunc "test_take_vstr" 17
                compExportCoreFunc "dtor_count" 2
            ]
        ]

    let hVar = createHost emptyCapabilities
    match instantiateComponent hVar varRootComp 50000 1 with
    | Err e -> check (sprintf "w7-var-inst (%A)" e) false
    | Ok lc ->
        let oVar = componentOwnerId lc
        check "w7-var-bridge-empty-padded" (
            callComponentExport lc "test_take_v" [| 0L; 0L |] 20000 |> function Ok r -> r.ReturnValue = 1111L | _ -> false)
        check "w7-var-bridge-own" (
            (callComponentExport lc "test_take_v" [| 1L; 3333L |] 20000 |> function Ok r -> r.ReturnValue = 3333L | _ -> false)
            && (callComponentExport lc "dtor_count" [||] 5000 |> function Ok r -> r.ReturnValue = 1L | _ -> false)
            && activeGuestResourceCount hVar = 0)
        check "w7-var-bridge-borrow" (
            (callComponentExport lc "test_take_v" [| 2L; 4444L |] 20000 |> function Ok r -> r.ReturnValue = 4444L | _ -> false)
            && (callComponentExport lc "dtor_count" [||] 5000 |> function Ok r -> r.ReturnValue = 2L | _ -> false)
            && activeGuestResourceCount hVar = 0)
        check "w7-var-bridge-borrow-trap-unwinds" (
            match callComponentExport lc "test_take_v_brw_trap" [| 2L; 5555L |] 20000 with
            | Err Inval ->
                let mutable foundH = 0
                let mutable foundRT = 0
                for h = 1 to 16 do
                    for rt = 1 to 8 do
                        if foundH = 0 && guestResourceRep hVar oVar rt h = Ok 5555L then
                            foundH <- h; foundRT <- rt
                foundH > 0
                && guestResourceBorrowCount hVar foundH = Ok 0
                && guestResourceDrop hVar oVar foundRT foundH = Ok ()
                && activeGuestResourceCount hVar = 0
            | _ -> false)
        check "w7-var-bridge-wide-u64" (
            callComponentExport lc "test_take_v" [| 3L; int64 0x0123456789ABCDEFUL |] 20000
            |> function Ok r -> r.ReturnValue = int64 0x0123456789ABCDEFUL | _ -> false)
        check "w7-var-bridge-invalid-disc" (
            callComponentExport lc "test_take_v" [| 4L; 0L |] 20000 = Err Inval)
        check "w7-var-bridge-ret-own" (
            (callComponentExport lc "test_make_v" [| 1L; 6666L |] 20000 |> function Ok r -> r.ReturnValue = 6666L | _ -> false)
            && (callComponentExport lc "dtor_count" [||] 5000 |> function Ok r -> r.ReturnValue = 4L | _ -> false)
            && activeGuestResourceCount hVar = 0)
        check "w7-var-bridge-ret-num" (
            callComponentExport lc "test_make_v" [| 2L; 7777L |] 20000
            |> function Ok r -> r.ReturnValue = 7777L | _ -> false)
        check "w7-var-bridge-ret-wide" (
            callComponentExport lc "test_make_v" [| 3L; int64 0xFEDCBA9876543210UL |] 20000
            |> function Ok r -> r.ReturnValue = int64 0xFEDCBA9876543210UL | _ -> false)
        check "w7-vstr-none-pad-and-tail" (
            callComponentExport lc "test_take_vstr" [| 0L; 0xAAAAL; 0xBBBBL; 91L |] 20000
            |> function Ok r -> r.ReturnValue = 91L | _ -> false)
        check "w7-vstr-code-pad-and-tail" (
            callComponentExport lc "test_take_vstr" [| 1L; 42L; 0xCCCCL; 7L |] 20000
            |> function Ok r -> r.ReturnValue = 49L | _ -> false)
        check "w7-vstr-text-and-tail" (
            callComponentExport lc "test_take_vstr" [| 2L; 0L; 0L; 5L |] 20000
            |> function Ok r -> r.ReturnValue = 10425L | _ -> false)
        check "w7-vstr-own-pad-and-tail" (
            (callComponentExport lc "test_take_vstr" [| 3L; 800L; 0L; 12L |] 20000 |> function Ok r -> r.ReturnValue = 812L | _ -> false)
            && (callComponentExport lc "dtor_count" [||] 5000 |> function Ok r -> r.ReturnValue = 5L | _ -> false))

    // --- C. Static link-time rejection of variant returning borrow<R> (moved from runtime in W8)
    //        AND result<u32, borrow<R>> (err-branch borrow param + trap unwind) across TypedBridge ---
    let brwCalleeLogic =
        buildWasm
            [ funcType [ i32t ] []                                           // 0: drop
              funcType [ i32t ] [ i32t ]                                     // 1: new / rep
              funcType [ i32t; i32t; i32t; i32t ] [ i32t ]                   // 2: realloc
              funcType [ i32t; i32t ] [ i32t ] ]                             // 3: take_res_err_brw
            [ impFunc "r" "drop" 0; impFunc "r" "new" 1; impFunc "r" "rep" 1 ]
            [ 2; 3; 3 ] 1 1
            [ expMem "memory" 0
              expFunc "cabi_realloc" 3
              expFunc "take_res_err_brw" 4
              expFunc "take_res_err_brw_trap" 5 ]
            [ reallocBody
              codeBody [] (cat [
                  opLocalGet 0; opI32Eqz;
                  [| 0x04uy; 0x7Fuy |];
                      opLocalGet 1;
                  [| 0x05uy |];
                      opLocalGet 1; opCall 2;
                  [| 0x0Buy |]
              ])
              codeBody [] [| 0x00uy |] ]
            [ dataSeg 0 [| 0x00uy; 0x02uy; 0x00uy; 0x00uy |] ]

    let brwCalleeNested =
        buildComponent [
            compImportSec [ cat [ compName false "r"; [| 0x03uy; 0x01uy |] ] ]     // type 0: R
            compCoreModSec brwCalleeLogic                                           // coreMod 0
            compTypeSec [
                [| 0x68uy; 0x00uy |]                                                // type 1: borrow<R>
                [| 0x6Auy; 0x01uy; 0x79uy; 0x01uy; 0x01uy |]                        // type 2: result<u32, borrow<R>>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x02uy; 0x00uy; 0x79uy |] ] // type 3: (result<u32,borrow<R>>)->u32
            ]
            compCanonSec [
                compCanonResourceNew 0                                              // coreFunc 0
                compCanonResourceDrop 0                                             // coreFunc 1
                compCanonResourceRep 0                                              // coreFunc 2
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("drop", 0x00uy, 1); ("new", 0x00uy, 0); ("rep", 0x00uy, 2)
                ]                                                                   // coreInst 0
                compCoreInstInstantiate 0 [ ("r", 0) ]                              // coreInst 1
            ]
            compAliasSec [
                compAliasCoreExport 0x02uy 1 "memory"                               // coreMem 0
                compAliasCoreExport 0x00uy 1 "cabi_realloc"                         // coreFunc 3
                compAliasCoreExport 0x00uy 1 "take_res_err_brw"                     // coreFunc 4
                compAliasCoreExport 0x00uy 1 "take_res_err_brw_trap"                // coreFunc 5
            ]
            compCanonSec [
                compCanonLift 4 [] 3                                                // compFunc 0
                compCanonLift 5 [] 3                                                // compFunc 1
            ]
            compExportSec [
                compExport false "take_res_err_brw" 0x01uy 0
                compExport false "take_res_err_brw_trap" 0x01uy 1
            ]
        ]

    let brwCallerLogic =
        buildWasm
            [ funcType [ i32t ] []                                           // 0: drop
              funcType [ i32t ] [ i32t ]                                     // 1: new / rep
              funcType [ i32t; i32t ] [ i32t ] ]                             // 2: take_res_err_brw / call_take
            [ impFunc "r" "drop" 0; impFunc "r" "new" 1; impFunc "r" "rep" 1
              impFunc "b" "take_res_err_brw" 2; impFunc "b" "take_res_err_brw_trap" 2 ]
            [ 2; 2 ] 0 0
            [ expFunc "test_take_res_err_brw" 5
              expFunc "test_take_res_err_brw_trap" 6 ]
            [ codeBody [ (2, i32t) ] (cat [
                  opLocalGet 0; opI32Eqz;
                  [| 0x04uy; 0x7Fuy |];
                      opI32Const 0; opLocalGet 1; opCall 3;
                  [| 0x05uy |];
                      opLocalGet 1; opCall 1; opLocalSet 2;
                      opI32Const 1; opLocalGet 2; opCall 3; opLocalSet 3;
                      opLocalGet 2; opCall 0;
                      opLocalGet 3;
                  [| 0x0Buy |]
              ])
              codeBody [ (1, i32t) ] (cat [
                  opLocalGet 1; opCall 1; opLocalSet 2
                  opI32Const 1; opLocalGet 2; opCall 4
              ]) ]
            []

    let brwRootComp =
        buildComponent [
            compCoreModSec memDtorModW7                                             // coreMod 0
            compCoreModSec brwCallerLogic                                           // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]                        // coreInst 0
            compAliasSec [
                compAliasCoreExport 0x02uy 0 "memory"                               // coreMem 0
                compAliasCoreExport 0x00uy 0 "cabi_realloc"                         // coreFunc 0
                compAliasCoreExport 0x00uy 0 "dtor"                                 // coreFunc 1
                compAliasCoreExport 0x00uy 0 "dtor_count"                           // coreFunc 2
            ]
            compTypeSec [ compTypeResource i32t (Some 1) ]                          // type 0: R
            compCanonSec [
                compCanonResourceNew 0                                              // coreFunc 3
                compCanonResourceRep 0                                              // coreFunc 4
                compCanonResourceDrop 0                                             // coreFunc 5
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("new", 0x00uy, 3); ("rep", 0x00uy, 4); ("drop", 0x00uy, 5)
                ]                                                                   // coreInst 1 (r)
            ]
            (0x04uy, brwCalleeNested)                                               // nestedComp 0
            compInstSec [ compInstInstantiate 0 [ ("r", 0x03uy, None, 0) ] ]        // compInst 0 (b)
            compAliasSec [
                compAliasExport 0x01uy 0 "take_res_err_brw"                         // compFunc 0
                compAliasExport 0x01uy 0 "take_res_err_brw_trap"                    // compFunc 1
            ]
            compCanonSec [
                compCanonLower 0 []                                                 // coreFunc 6
                compCanonLower 1 []                                                 // coreFunc 7
            ]
            compCoreInstSec [
                compCoreInstFromExports [
                    ("take_res_err_brw", 0x00uy, 6); ("take_res_err_brw_trap", 0x00uy, 7)
                ]                                                                   // coreInst 2 (b)
                compCoreInstInstantiate 1 [ ("r", 1); ("b", 2) ]                    // coreInst 3 (caller)
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 3 "test_take_res_err_brw"                // coreFunc 8
                compAliasCoreExport 0x00uy 3 "test_take_res_err_brw_trap"           // coreFunc 9
            ]
            compExportSec [
                compExportCoreFunc "test_take_res_err_brw" 8
                compExportCoreFunc "test_take_res_err_brw_trap" 9
                compExportCoreFunc "dtor_count" 2
            ]
        ]

    let hBrw = createHost emptyCapabilities
    match instantiateComponent hBrw brwRootComp 50000 1 with
    | Err e -> check (sprintf "w7-brw-inst (%A)" e) false
    | Ok lc ->
        let oBrw = componentOwnerId lc
        check "w7-res-err-borrow-ok-path" (
            (callComponentExport lc "test_take_res_err_brw" [| 0L; 222L |] 20000 |> function Ok r -> r.ReturnValue = 222L | _ -> false)
            && activeGuestResourceCount hBrw = 0)
        check "w7-res-err-borrow-err-path" (
            (callComponentExport lc "test_take_res_err_brw" [| 1L; 333L |] 20000 |> function Ok r -> r.ReturnValue = 333L | _ -> false)
            && (callComponentExport lc "dtor_count" [||] 5000 |> function Ok r -> r.ReturnValue = 1L | _ -> false)
            && activeGuestResourceCount hBrw = 0)
        check "w7-res-err-borrow-trap-unwinds" (
            match callComponentExport lc "test_take_res_err_brw_trap" [| 1L; 444L |] 20000 with
            | Err Inval ->
                let mutable foundH = 0
                let mutable foundRT = 0
                for h = 1 to 32 do
                    for rt = 1 to 8 do
                        if foundH = 0 && guestResourceRep hBrw oBrw rt h = Ok 444L then
                            foundH <- h; foundRT <- rt
                foundH > 0
                && guestResourceBorrowCount hBrw foundH = Ok 0
                && guestResourceDrop hBrw oBrw foundRT foundH = Ok ()
                && activeGuestResourceCount hBrw = 0
            | _ -> false)

    // --- D. Mixed-width result<f32, f64> and result<string, u32> across real component binaries ---
    let fResMod =
        buildWasm
            [ funcType [ i32t; i64t ] [ i32t ]                               // 0: echo_res_f32_f64 -> retptr
              funcType [ i32t; i64t ] [ i64t ]                               // 1: raw_payload_bits
              funcType [ i32t; i64t ] [ i32t ] ]                             // 2: bad_disc_f32_f64 -> retptr
            []
            [ 0; 1; 2 ] 1 1
            [ expMem "memory" 0
              expFunc "echo" 0
              expFunc "raw_bits" 1
              expFunc "bad_disc" 2 ]
            [ codeBody [] (cat [
                  opI32Const 128; opLocalGet 0; [| 0x3Auy; 0x00uy; 0x00uy |];
                  opI32Const 128; opLocalGet 1; [| 0x37uy; 0x03uy; 0x08uy |];
                  opI32Const 128
              ])
              codeBody [] (opLocalGet 1)
              codeBody [] (cat [
                  opI32Const 128; opI32Const 2; [| 0x3Auy; 0x00uy; 0x00uy |];
                  opI32Const 128
              ]) ]
            [ dataSeg 0 [| 0x00uy; 0x01uy; 0x00uy; 0x00uy |] ]

    let fResComp =
        buildComponent [
            compCoreModSec fResMod                                                  // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]                        // coreInst 0
            compAliasSec [
                compAliasCoreExport 0x02uy 0 "memory"                               // coreMem 0
                compAliasCoreExport 0x00uy 0 "echo"                                 // coreFunc 0
                compAliasCoreExport 0x00uy 0 "raw_bits"                             // coreFunc 1
                compAliasCoreExport 0x00uy 0 "bad_disc"                             // coreFunc 2
            ]
            compTypeSec [
                [| 0x6Auy; 0x01uy; 0x76uy; 0x01uy; 0x75uy |]                        // type 0: result<f32, f64>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "r"; [| 0x00uy; 0x00uy; 0x00uy |] ] // type 1
                cat [ [| 0x40uy; 0x01uy |]; wasmName "r"; [| 0x00uy; 0x00uy; 0x77uy |] ] // type 2
            ]
            compCanonSec [
                compCanonLift 0 [ compCanonOptMem 0 ] 1                             // compFunc 0: echo
                compCanonLift 1 [] 2                                                // compFunc 1: raw_bits
                compCanonLift 2 [ compCanonOptMem 0 ] 1                             // compFunc 2: bad_disc
            ]
            compExportSec [
                compExport false "echo" 0x01uy 0
                compExport false "raw_bits" 0x01uy 1
                compExport false "bad_disc" 0x01uy 2
            ]
        ]

    let hFRes = createHost emptyCapabilities
    match instantiateComponent hFRes fResComp 30000 1 with
    | Err e -> check (sprintf "w7-fres-inst (%A)" e) false
    | Ok lc ->
        check "w7-fres-ok-neg-zero" (
            callComponentExportTyped lc "echo" [| CValResultOk (Some (CValF32 0x80000000u)) |] 10000
                = Ok (Some (CValResultOk (Some (CValF32 0x80000000u)))))
        check "w7-fres-ok-neg-zext-slot" (
            callComponentExportTyped lc "raw_bits" [| CValResultOk (Some (CValF32 0xBFC00000u)) |] 10000
                = Ok (Some (CValU64 0x00000000BFC00000UL)))
        check "w7-fres-ok-nan-canon" (
            callComponentExportTyped lc "echo" [| CValResultOk (Some (CValF32 0x7FC01234u)) |] 10000
                = Ok (Some (CValResultOk (Some (CValF32 0x7FC00000u)))))
        check "w7-fres-ok-snan-canon" (
            callComponentExportTyped lc "echo" [| CValResultOk (Some (CValF32 0x7F800001u)) |] 10000
                = Ok (Some (CValResultOk (Some (CValF32 0x7FC00000u)))))
        check "w7-fres-err-neg-inf" (
            callComponentExportTyped lc "echo" [| CValResultErr (Some (CValF64 0xFFF0000000000000UL)) |] 10000
                = Ok (Some (CValResultErr (Some (CValF64 0xFFF0000000000000UL)))))
        check "w7-fres-err-pi" (
            callComponentExportTyped lc "echo" [| CValResultErr (Some (CValF64 0x400921FB54442D18UL)) |] 10000
                = Ok (Some (CValResultErr (Some (CValF64 0x400921FB54442D18UL)))))
        check "w7-fres-err-subnormal" (
            callComponentExportTyped lc "echo" [| CValResultErr (Some (CValF64 0x0000000000000001UL)) |] 10000
                = Ok (Some (CValResultErr (Some (CValF64 0x0000000000000001UL)))))
        check "w7-fres-err-nan-canon" (
            callComponentExportTyped lc "echo" [| CValResultErr (Some (CValF64 0x7FF800000000ABCDUL)) |] 10000
                = Ok (Some (CValResultErr (Some (CValF64 0x7FF8000000000000UL)))))
        check "w7-fres-reject-bad-disc" (
            callComponentExportTyped lc "bad_disc" [| CValResultOk (Some (CValF32 0x3F800000u)) |] 10000 = Err Inval)

    let sResMod =
        buildWasm
            [ funcType [ i32t; i32t; i32t ] [ i32t ]                         // 0: echo_res_str_u32 -> retptr
              funcType [ i32t; i32t; i32t; i32t ] [ i32t ]                   // 1: check_pad_and_tail
              funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]                 // 2: realloc
            []
            [ 0; 1; 2 ] 1 1
            [ expMem "memory" 0
              expFunc "echo" 0
              expFunc "check_pad_and_tail" 1
              expFunc "cabi_realloc" 2 ]
            [ codeBody [] (cat [
                  opI32Const 128; opLocalGet 0; [| 0x3Auy; 0x00uy; 0x00uy |];
                  opI32Const 128; opLocalGet 1; [| 0x36uy; 0x02uy; 0x04uy |];
                  opI32Const 128; opLocalGet 2; [| 0x36uy; 0x02uy; 0x08uy |];
                  opI32Const 128
              ])
              codeBody [] (cat [
                  opLocalGet 0; opI32Const 1; [| 0x46uy |];
                  [| 0x04uy; 0x7Fuy |];
                      opLocalGet 2;
                      [| 0x04uy; 0x40uy |]; [| 0x00uy |]; [| 0x0Buy |];
                      opLocalGet 1; opLocalGet 3; [| 0x73uy |];
                  [| 0x05uy |];
                      opLocalGet 2; opLocalGet 3; opI32Add;
                  [| 0x0Buy |]
              ])
              reallocBody ]
            [ dataSeg 0 [| 0x00uy; 0x01uy; 0x00uy; 0x00uy |] ]

    let sResComp =
        buildComponent [
            compCoreModSec sResMod                                                  // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]                        // coreInst 0
            compAliasSec [
                compAliasCoreExport 0x02uy 0 "memory"                               // coreMem 0
                compAliasCoreExport 0x00uy 0 "cabi_realloc"                         // coreFunc 0
                compAliasCoreExport 0x00uy 0 "echo"                                 // coreFunc 1
                compAliasCoreExport 0x00uy 0 "check_pad_and_tail"                   // coreFunc 2
            ]
            compTypeSec [
                [| 0x6Auy; 0x01uy; 0x73uy; 0x01uy; 0x79uy |]                        // type 0: result<string, u32>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "r"; [| 0x00uy; 0x00uy; 0x00uy |] ] // type 1
                cat [ [| 0x40uy; 0x02uy |]; wasmName "r"; [| 0x00uy |]; wasmName "t"; [| 0x79uy; 0x00uy; 0x79uy |] ] // type 2
            ]
            compCanonSec [
                compCanonLift 1 [ compCanonOptMem 0; compCanonOptRealloc 0 ] 1      // compFunc 0: echo
                compCanonLift 2 [ compCanonOptMem 0; compCanonOptRealloc 0 ] 2      // compFunc 1: check_pad_and_tail
            ]
            compExportSec [
                compExport false "echo" 0x01uy 0
                compExport false "check_pad_and_tail" 0x01uy 1
            ]
        ]

    let hSRes = createHost emptyCapabilities
    match instantiateComponent hSRes sResComp 30000 1 with
    | Err e -> check (sprintf "w7-sres-inst (%A)" e) false
    | Ok lc ->
        check "w7-sres-ok-utf8" (
            callComponentExportTyped lc "echo" [| CValResultOk (Some (CValString "hello-w7-\u03B1")) |] 10000
                = Ok (Some (CValResultOk (Some (CValString "hello-w7-\u03B1")))))
        check "w7-sres-ok-empty" (
            callComponentExportTyped lc "echo" [| CValResultOk (Some (CValString "")) |] 10000
                = Ok (Some (CValResultOk (Some (CValString "")))))
        check "w7-sres-err-u32" (
            callComponentExportTyped lc "echo" [| CValResultErr (Some (CValU32 0xDEADBEEFu)) |] 10000
                = Ok (Some (CValResultErr (Some (CValU32 0xDEADBEEFu)))))
        check "w7-sres-err-pad-zero-and-tail" (
            callComponentExportTyped lc "check_pad_and_tail" [| CValResultErr (Some (CValU32 0x0F00u)); CValU32 0x00ABu |] 10000
                = Ok (Some (CValU32 0x0FABu)))
        check "w7-sres-ok-len-and-tail" (
            callComponentExportTyped lc "check_pad_and_tail" [| CValResultOk (Some (CValString "abcdef")); CValU32 10u |] 10000
                = Ok (Some (CValU32 16u)))

    // Cross-component TypedBridge round-trip for result<f32, f64> and result<string, u32>
    // verifying zero-padding of slot 2 on Err(u32) even when caller passes dirty 0x77777777!
    let padBridgeCallee =
        buildComponent [
            compCoreModSec sResMod                                                  // coreMod 0
            compCoreModSec fResMod                                                  // coreMod 1
            compCoreInstSec [
                compCoreInstInstantiate 0 []                                        // coreInst 0 (sRes)
                compCoreInstInstantiate 1 []                                        // coreInst 1 (fRes)
            ]
            compAliasSec [
                compAliasCoreExport 0x02uy 0 "memory"                               // coreMem 0
                compAliasCoreExport 0x00uy 0 "cabi_realloc"                         // coreFunc 0
                compAliasCoreExport 0x00uy 0 "check_pad_and_tail"                   // coreFunc 1
                compAliasCoreExport 0x02uy 1 "memory"                               // coreMem 1
                compAliasCoreExport 0x00uy 1 "echo"                                 // coreFunc 2
            ]
            compTypeSec [
                [| 0x6Auy; 0x01uy; 0x73uy; 0x01uy; 0x79uy |]                        // type 0: result<string, u32>
                [| 0x6Auy; 0x01uy; 0x76uy; 0x01uy; 0x75uy |]                        // type 1: result<f32, f64>
                cat [ [| 0x40uy; 0x02uy |]; wasmName "r"; [| 0x00uy |]; wasmName "t"; [| 0x79uy; 0x00uy; 0x79uy |] ] // type 2
                cat [ [| 0x40uy; 0x01uy |]; wasmName "r"; [| 0x01uy; 0x00uy; 0x01uy |] ] // type 3
            ]
            compCanonSec [
                compCanonLift 1 [ compCanonOptMem 0; compCanonOptRealloc 0 ] 2      // compFunc 0: sres_pad
                compCanonLift 2 [ compCanonOptMem 1 ] 3                             // compFunc 1: fres_echo
            ]
            compExportSec [
                compExport false "sres_pad" 0x01uy 0
                compExport false "fres_echo" 0x01uy 1
            ]
        ]

    let padBridgeCallerLogic =
        buildWasm
            [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ]                   // 0: imp sres_pad
              funcType [ i32t; i64t; i32t ] []                               // 1: imp fres_echo
              funcType [ i32t; i32t ] []                                     // 2: store8
              funcType [ i32t; i64t ] []                                     // 3: store64
              funcType [ i32t ] [ i64t ]                                     // 4: load64
              funcType [ i32t; i32t ] [ i32t ]                               // 5: test_sres_err_dirty
              funcType [ i32t ] [ i32t ]                                     // 6: test_sres_ok
              funcType [ i32t; i64t ] [ i64t ] ]                             // 7: test_fres_echo
            [ impFunc "b" "sres_pad" 0; impFunc "b" "fres_echo" 1
              impFunc "m" "store8" 2; impFunc "m" "store64" 3; impFunc "m" "load64" 4 ]
            [ 5; 6; 7 ] 0 0
            [ expFunc "test_sres_err_dirty" 5
              expFunc "test_sres_ok" 6
              expFunc "test_fres_echo" 7 ]
            [ codeBody [] (cat [
                  opI32Const 1; opLocalGet 0; opI32Const 0x77777777; opLocalGet 1; opCall 0
              ])
              codeBody [] (cat [
                  opI32Const 64; opI32Const 120; opCall 2
                  opI32Const 65; opI32Const 121; opCall 2
                  opI32Const 0; opI32Const 64; opI32Const 2; opLocalGet 0; opCall 0
              ])
              codeBody [] (cat [
                  opI32Const 32; [| 0x42uy; 0x7Fuy |]; opCall 3
                  opI32Const 40; [| 0x42uy; 0x7Fuy |]; opCall 3
                  opLocalGet 0; opLocalGet 1; opI32Const 32; opCall 1
                  opI32Const 40; opCall 4
              ]) ]
            []

    let padBridgeRoot =
        buildComponent [
            compCoreModSec memDtorModW7                                             // coreMod 0
            compCoreModSec padBridgeCallerLogic                                     // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]                        // coreInst 0
            compAliasSec [
                compAliasCoreExport 0x02uy 0 "memory"                               // coreMem 0
                compAliasCoreExport 0x00uy 0 "cabi_realloc"                         // coreFunc 0
                compAliasCoreExport 0x00uy 0 "store8"                               // coreFunc 1
                compAliasCoreExport 0x00uy 0 "store64"                              // coreFunc 2
                compAliasCoreExport 0x00uy 0 "load64"                               // coreFunc 3
            ]
            (0x04uy, padBridgeCallee)                                               // nestedComp 0
            compInstSec [ compInstInstantiate 0 [] ]                                // compInst 0
            compAliasSec [
                compAliasExport 0x01uy 0 "sres_pad"                                 // compFunc 0
                compAliasExport 0x01uy 0 "fres_echo"                                // compFunc 1
            ]
            compCanonSec [
                compCanonLower 0 [ compCanonOptMem 0; compCanonOptRealloc 0 ]       // coreFunc 4
                compCanonLower 1 [ compCanonOptMem 0 ]                              // coreFunc 5
            ]
            compCoreInstSec [
                compCoreInstFromExports [ ("sres_pad", 0x00uy, 4); ("fres_echo", 0x00uy, 5) ] // coreInst 1
                compCoreInstFromExports [ ("store8", 0x00uy, 1); ("store64", 0x00uy, 2); ("load64", 0x00uy, 3) ] // coreInst 2
                compCoreInstInstantiate 1 [ ("b", 1); ("m", 2) ]                    // coreInst 3
            ]
            compAliasSec [
                compAliasCoreExport 0x00uy 3 "test_sres_err_dirty"                  // coreFunc 6
                compAliasCoreExport 0x00uy 3 "test_sres_ok"                         // coreFunc 7
                compAliasCoreExport 0x00uy 3 "test_fres_echo"                       // coreFunc 8
            ]
            compExportSec [
                compExportCoreFunc "test_sres_err_dirty" 6
                compExportCoreFunc "test_sres_ok" 7
                compExportCoreFunc "test_fres_echo" 8
            ]
        ]

    let hPad = createHost emptyCapabilities
    match instantiateComponent hPad padBridgeRoot 50000 1 with
    | Err e -> check (sprintf "w7-pad-bridge-inst (%A)" e) false
    | Ok lc ->
        check "w7-pad-bridge-sres-err-zeroed" (
            callComponentExport lc "test_sres_err_dirty" [| 0x0F00L; 0x0055L |] 20000
            |> function Ok r -> r.ReturnValue = 0x0F55L | _ -> false)
        check "w7-pad-bridge-sres-ok-tail" (
            callComponentExport lc "test_sres_ok" [| 9L |] 20000
            |> function Ok r -> r.ReturnValue = 11L | _ -> false)
        check "w7-pad-bridge-fres-ok-nan-canon" (
            callComponentExport lc "test_fres_echo" [| 0L; 0x7FC01234L |] 20000
            |> function Ok r -> uint32 r.ReturnValue = 0x7FC00000u | _ -> false)
        check "w7-pad-bridge-fres-err-nan-canon" (
            callComponentExport lc "test_fres_echo" [| 1L; int64 0x7FF8000000001234UL |] 20000
            |> function Ok r -> uint64 r.ReturnValue = 0x7FF8000000000000UL | _ -> false)
        check "w7-pad-bridge-fres-err-neg-inf" (
            callComponentExport lc "test_fres_echo" [| 1L; int64 0xFFF0000000000000UL |] 20000
            |> function Ok r -> uint64 r.ReturnValue = 0xFFF0000000000000UL | _ -> false)

// ============================================================================
// 25. Wave 8: Static borrow-return rejection, aligned cabiFlatType, large
//             variants & transferHandlesInValueWithUndo variant-None rejection
// ============================================================================

let testWave8 () =
    let compExportCoreFunc (name: string) (idx: int) : byte[] =
        cat [ [| 0x00uy |]; wasmName name; [| 0x00uy; 0x00uy |]; lebU32 (uint32 idx); [| 0x00uy |] ]
    let compVariantType (cases: (string * byte[] option) list) : byte[] =
        let encCase (nm, ptOpt) =
            match ptOpt with
            | None -> cat [ wasmName nm; [| 0x00uy; 0x00uy |] ]
            | Some pt -> cat [ wasmName nm; [| 0x01uy |]; pt; [| 0x00uy |] ]
        cat ([ [| 0x71uy |]; lebU32 (uint32 cases.Length) ] @ (cases |> List.map encCase))
    let compRecordType (fields: (string * byte[]) list) : byte[] =
        let encF (nm, ty) = cat [ wasmName nm; ty ]
        cat ([ [| 0x72uy |]; lebU32 (uint32 fields.Length) ] @ (fields |> List.map encF))
    let compTupleType (elems: byte[] list) : byte[] =
        cat ([ [| 0x6Euy |]; lebU32 (uint32 elems.Length) ] @ elems)
    let reallocBody =
        codeBody [ (1, i32t) ] (cat [
            opI32Const 0; opI32Load 0
            opLocalGet 2; opI32Const 1; opI32Sub; opI32Add
            opI32Const 0; opLocalGet 2; opI32Sub; [| 0x71uy |]
            opLocalTee 4
            opI32Const 0; opLocalGet 4; opLocalGet 3; opI32Add; opI32Store 0
            opLocalGet 4
        ])

    // --- A. cabiHasBorrow direct unit tests (including >272-case variant cursor check) ---
    check "w8-has-borrow-prims-false" (
        not (cabiHasBorrow CabiBool)
        && not (cabiHasBorrow CabiU32)
        && not (cabiHasBorrow CabiF64)
        && not (cabiHasBorrow CabiString)
        && not (cabiHasBorrow (CabiEnum [| "a"; "b" |]))
        && not (cabiHasBorrow (CabiFlags [| "x"; "y" |])))
    check "w8-has-borrow-own-false" (
        not (cabiHasBorrow (CabiOwn 1))
        && not (cabiHasBorrow (CabiList (CabiOwn 1)))
        && not (cabiHasBorrow (CabiOption (CabiOwn 1)))
        && not (cabiHasBorrow (CabiResult (Some (CabiOwn 1), Some (CabiOwn 2))))
        && not (cabiHasBorrow (CabiTuple [| CabiU32; CabiOwn 1 |]))
        && not (cabiHasBorrow (CabiRecord [| { Name = "a"; Ty = CabiOwn 1 } |]))
        && not (cabiHasBorrow (CabiVariant [| { Name = "u"; Payload = None }; { Name = "o"; Payload = Some (CabiOwn 1) } |])))
    check "w8-has-borrow-compounds-true" (
        cabiHasBorrow (CabiBorrow 1)
        && cabiHasBorrow (CabiList (CabiBorrow 1))
        && cabiHasBorrow (CabiOption (CabiBorrow 1))
        && cabiHasBorrow (CabiResult (Some (CabiBorrow 1), Some CabiU32))
        && cabiHasBorrow (CabiResult (Some CabiU32, Some (CabiBorrow 1)))
        && cabiHasBorrow (CabiTuple [| CabiU32; CabiBorrow 1 |])
        && cabiHasBorrow (CabiRecord [| { Name = "id"; Ty = CabiU32 }; { Name = "h"; Ty = CabiBorrow 1 } |])
        && cabiHasBorrow (CabiVariant [| { Name = "u"; Payload = None }; { Name = "b"; Payload = Some (CabiBorrow 1) } |])
        && cabiHasBorrow (CabiTuple [| CabiU32; CabiOption (CabiRecord [| { Name = "xs"; Ty = CabiList (CabiBorrow 1) } |]) |]))

    let largeVarNoBorrow =
        CabiVariant (Array.init 300 (fun i -> { Name = sprintf "c%d" i; Payload = Some CabiU32 }))
    let largeVarTailBorrow =
        CabiVariant (Array.init 300 (fun i -> { Name = sprintf "c%d" i; Payload = Some (if i = 299 then CabiBorrow 1 else CabiU32) }))
    check "w8-has-borrow-300-case-no-borrow-false" (not (cabiHasBorrow largeVarNoBorrow))
    check "w8-has-borrow-300-case-tail-borrow-true" (cabiHasBorrow largeVarTailBorrow)

    let mutable deepNoBorrow = CabiU32
    for _ = 1 to maxCabiDepth + 1 do
        deepNoBorrow <- CabiOption deepNoBorrow
    check "w8-has-borrow-over-depth-fails-closed" (cabiHasBorrow deepNoBorrow)

    // --- B. Static link-time rejection of canon lift / import returning borrow<R> ---
    let mkLiftBorrowRetComp (extraTypes: byte[] list) (resTypeRef: byte[]) (coreRet: byte list) (opts: byte[] list) =
        let logicMod =
            buildWasm
                [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ]
                  funcType [ i32t ] coreRet ]
                [] [ 0; 1 ] 1 1
                [ expMem "memory" 0; expFunc "cabi_realloc" 0; expFunc "f" 1 ]
                [ reallocBody; codeBody [] (if coreRet.IsEmpty then [||] else opI32Const 0) ]
                []
        let baseIdx = 2 + extraTypes.Length
        buildComponent [
            compCoreModSec logicMod
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [
                compAliasCoreExport 0x02uy 0 "memory"
                compAliasCoreExport 0x00uy 0 "cabi_realloc"
                compAliasCoreExport 0x00uy 0 "f"
            ]
            compTypeSec (
                [ compTypeResource i32t None                                          // type 0: R
                  [| 0x68uy; 0x00uy |] ]                                              // type 1: borrow<R>
                @ extraTypes
                @ [ cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x00uy |]; resTypeRef ] ]
            )
            compCanonSec [ compCanonLift 1 opts baseIdx ]
            compExportSec [ compExport false "f" 0x01uy 0 ]
        ]

    let checkStaticLiftBorrowRejected (label: string) (compBytes: byte[]) =
        let h = createHost emptyCapabilities
        check label (match instantiateComponent h compBytes 10000 1 with Err Inval -> true | _ -> false)

    checkStaticLiftBorrowRejected "w8-static-lift-ret-borrow" (
        mkLiftBorrowRetComp [] [| 0x01uy |] [ i32t ] [])
    checkStaticLiftBorrowRejected "w8-static-lift-ret-list-borrow" (
        mkLiftBorrowRetComp [ [| 0x70uy; 0x01uy |] ] [| 0x02uy |] [] [ compCanonOptMem 0 ])
    checkStaticLiftBorrowRejected "w8-static-lift-ret-opt-borrow" (
        mkLiftBorrowRetComp [ [| 0x6Buy; 0x01uy |] ] [| 0x02uy |] [] [ compCanonOptMem 0 ])
    checkStaticLiftBorrowRejected "w8-static-lift-ret-res-ok-borrow" (
        mkLiftBorrowRetComp [ [| 0x6Auy; 0x01uy; 0x01uy; 0x01uy; 0x79uy |] ] [| 0x02uy |] [] [ compCanonOptMem 0 ])
    checkStaticLiftBorrowRejected "w8-static-lift-ret-res-err-borrow" (
        mkLiftBorrowRetComp [ [| 0x6Auy; 0x01uy; 0x79uy; 0x01uy; 0x01uy |] ] [| 0x02uy |] [] [ compCanonOptMem 0 ])
    checkStaticLiftBorrowRejected "w8-static-lift-ret-var-borrow" (
        mkLiftBorrowRetComp [ compVariantType [ ("unit", None); ("brw", Some [| 0x01uy |]) ] ] [| 0x02uy |] [] [ compCanonOptMem 0 ])
    checkStaticLiftBorrowRejected "w8-static-lift-ret-tuple-borrow" (
        mkLiftBorrowRetComp [ compTupleType [ [| 0x79uy |]; [| 0x01uy |] ] ] [| 0x02uy |] [] [ compCanonOptMem 0 ])
    checkStaticLiftBorrowRejected "w8-static-lift-ret-record-borrow" (
        mkLiftBorrowRetComp [ compRecordType [ ("id", [| 0x79uy |]); ("h", [| 0x01uy |]) ] ] [| 0x02uy |] [] [ compCanonOptMem 0 ])
    checkStaticLiftBorrowRejected "w8-static-lift-ret-deep-borrow" (
        mkLiftBorrowRetComp
            [ [| 0x70uy; 0x01uy |]                                                    // 2: list<borrow<R>>
              compRecordType [ ("xs", [| 0x02uy |]) ]                                 // 3: record { xs }
              [| 0x6Buy; 0x03uy |]                                                    // 4: option<record>
              compTupleType [ [| 0x79uy |]; [| 0x04uy |] ] ]                          // 5: tuple<u32, option<record>>
            [| 0x05uy |] [] [ compCanonOptMem 0 ])

    // Positive control: returning own<R> (and list/option/variant of own<R>) still links cleanly!
    let liftOwnRetComp =
        let logicMod =
            buildWasm [ funcType [ i32t ] [ i32t ] ] [] [ 0 ] 0 0
                [ expFunc "f" 0 ] [ codeBody [] (opLocalGet 0) ] []
        buildComponent [
            compCoreModSec logicMod
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [ compAliasCoreExport 0x00uy 0 "f" ]
            compTypeSec [
                compTypeResource i32t None                                            // type 0: R
                [| 0x69uy; 0x00uy |]                                                  // type 1: own<R>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x00uy; 0x01uy |] ]
            ]
            compCanonSec [ compCanonLift 0 [] 2 ]
            compExportSec [ compExport false "f" 0x01uy 0 ]
        ]
    check "w8-static-lift-ret-own-allowed" (
        let h = createHost emptyCapabilities
        match instantiateComponent h liftOwnRetComp 10000 1 with Ok _ -> true | Err _ -> false)

    // Importing a host function typed as returning borrow<R> (to feed canon lower) fails closed at link time!
    let impBorrowLowerComp =
        buildComponent [
            compTypeSec [
                compTypeResource i32t None                                            // type 0: R
                [| 0x68uy; 0x00uy |]                                                  // type 1: borrow<R>
                cat [ [| 0x40uy; 0x00uy; 0x00uy; 0x01uy |] ]                          // type 2: () -> borrow<R>
            ]
            compImportSec [ compImportFunc false "wasi:random/random#get-random-u64" 2 ]
            compCanonSec [ compCanonLower 0 [] ]
        ]
    check "w8-static-import-lower-ret-borrow-rejected" (
        let h = createHost { emptyCapabilities with Rng = Some (deterministicRng 1UL) }
        match instantiateComponent h impBorrowLowerComp 10000 1 with Err Inval -> true | _ -> false)

    // --- C. Aligned cabiFlatType: nested option/result/variant inside tuple/record + large variants ---
    check "w8-flat-tuple-opt-u64-u32" (
        cabiFlatType (CabiTuple [| CabiOption CabiU64; CabiU32 |]) = Ok [| 0x7Fuy; 0x7Euy; 0x7Fuy |])
    check "w8-flat-tuple-opt-f32-f64" (
        cabiFlatType (CabiTuple [| CabiOption CabiF32; CabiF64 |]) = Ok [| 0x7Fuy; 0x7Duy; 0x7Cuy |])
    check "w8-flat-tuple-res-f32-f64-u32" (
        cabiFlatType (CabiTuple [| CabiResult (Some CabiF32, Some CabiF64); CabiU32 |]) = Ok [| 0x7Fuy; 0x7Euy; 0x7Fuy |])
    check "w8-flat-tuple-res-wide-u32" (
        cabiFlatType (CabiTuple [| CabiResult (Some CabiU32, Some (CabiTuple [| CabiU32; CabiU32 |])); CabiU32 |]) =
            Ok [| 0x7Fuy; 0x7Fuy; 0x7Fuy; 0x7Fuy |])
    check "w8-flat-tuple-unit-variant-u32" (
        cabiFlatType (CabiTuple [| CabiVariant [| { Name = "a"; Payload = None }; { Name = "b"; Payload = None } |]; CabiU32 |]) =
            Ok [| 0x7Fuy; 0x7Fuy |])
    check "w8-flat-tuple-unit-result-u32" (
        cabiFlatType (CabiTuple [| CabiResult (None, None); CabiU32 |]) = Ok [| 0x7Fuy; 0x7Fuy |])
    check "w8-flat-tuple-single-variant" (
        cabiFlatType (CabiTuple [| CabiVariant [| { Name = "a"; Payload = None }; { Name = "b"; Payload = Some CabiU64 } |] |]) =
            Ok [| 0x7Fuy; 0x7Euy |])

    let nestedRecTy =
        CabiRecord [|
            { Name = "a"; Ty = CabiOption CabiU64 }
            { Name = "b"; Ty = CabiVariant [| { Name = "x"; Payload = None }; { Name = "y"; Payload = Some (CabiTuple [| CabiF32; CabiF64 |]) } |] }
            { Name = "c"; Ty = CabiU32 }
        |]
    check "w8-flat-record-nested-opt-var" (
        cabiFlatType nestedRecTy = Ok [| 0x7Fuy; 0x7Euy; 0x7Fuy; 0x7Duy; 0x7Cuy; 0x7Fuy |])

    // Exact-size flat lower+lift round-trips (no extra slack slots!)
    let memW8 = Array.zeroCreate<byte> 4096
    let bumpW8 = match createCabiBump 64 2048 memW8.Length with Ok b -> b | Err e -> failwith (sprintf "bumpW8: %A" e)
    let allocW8 = cabiAllocOfBump bumpW8
    let memViewW8 = Some (struct (memW8, memW8.Length))

    let checkExactFlatRT (label: string) (ty: CabiType) (v: CabiVal) =
        match cabiFlatType ty with
        | Err _ -> check label false
        | Ok ft ->
            let buf = Array.create ft.Length 0x5A5A5A5AL
            match cabiLowerFlatValue (Some allocW8) memViewW8 ty v buf 0 with
            | Ok endL when endL = ft.Length ->
                match cabiLiftFlatValue memViewW8 ty buf 0 with
                | Ok (struct (lv, endR)) when endR = ft.Length -> check label (lv = v)
                | _ -> check label false
            | _ -> check label false

    checkExactFlatRT "w8-rt-tuple-opt-u64-some"
        (CabiTuple [| CabiOption CabiU64; CabiU32 |])
        (CValTuple [| CValOption (Some (CValU64 0x0123456789ABCDEFUL)); CValU32 42u |])
    checkExactFlatRT "w8-rt-tuple-opt-u64-none"
        (CabiTuple [| CabiOption CabiU64; CabiU32 |])
        (CValTuple [| CValOption None; CValU32 99u |])
    checkExactFlatRT "w8-rt-tuple-res-nested-ok"
        (CabiTuple [| CabiResult (Some CabiF32, Some (CabiTuple [| CabiU32; CabiU64 |])); CabiF64 |])
        (CValTuple [| CValResultOk (Some (CValF32 0x3FC00000u)); CValF64 0x400921FB54442D18UL |])
    checkExactFlatRT "w8-rt-tuple-res-nested-err"
        (CabiTuple [| CabiResult (Some CabiF32, Some (CabiTuple [| CabiU32; CabiU64 |])); CabiF64 |])
        (CValTuple [| CValResultErr (Some (CValTuple [| CValU32 7u; CValU64 0xDEADBEEFCAFEBABEUL |])); CValF64 0x3FF0000000000000UL |])
    checkExactFlatRT "w8-rt-record-nested-var-none"
        nestedRecTy
        (CValRecord [|
            { Name = "a"; Value = CValOption None }
            { Name = "b"; Value = CValVariant (0, None) }
            { Name = "c"; Value = CValU32 123u }
        |])
    checkExactFlatRT "w8-rt-record-nested-var-pair"
        nestedRecTy
        (CValRecord [|
            { Name = "a"; Value = CValOption (Some (CValU64 77UL)) }
            { Name = "b"; Value = CValVariant (1, Some (CValTuple [| CValF32 0x40400000u; CValF64 0x4014000000000000UL |])) }
            { Name = "c"; Value = CValU32 456u }
        |])

    // Large CabiVariant (lifting the 63-case cap up to maxCabiVariantCases)
    let mkLargeVar (n: int) (mkPayload: int -> CabiType option) =
        CabiVariant (Array.init n (fun i -> { Name = sprintf "k%d" i; Payload = mkPayload i }))

    let var64 =
        mkLargeVar 64 (fun i ->
            if i % 4 = 0 then Some CabiF32
            elif i % 4 = 1 then Some CabiF64
            elif i % 4 = 2 then Some (CabiTuple [| CabiU32; CabiU64 |])
            else Some CabiU32)
    check "w8-flat-variant-64-cases" (cabiFlatType var64 = Ok [| 0x7Fuy; 0x7Euy; 0x7Euy |])
    check "w8-flat-variant-256-cases" (
        cabiFlatType (mkLargeVar 256 (fun i -> Some (if i = 255 then CabiF64 else CabiU32))) = Ok [| 0x7Fuy; 0x7Euy |])
    check "w8-flat-variant-512-cases" (
        cabiFlatType (mkLargeVar 512 (fun i -> if i = 0 then Some CabiF32 elif i = 511 then Some CabiU32 else Some CabiF32)) = Ok [| 0x7Fuy; 0x7Fuy |])
    check "w8-flat-variant-max-cases" (
        cabiFlatType (mkLargeVar maxCabiVariantCases (fun i -> if i = 1 then Some CabiF32 elif i = maxCabiVariantCases - 1 then Some CabiU64 else None)) =
            Ok [| 0x7Fuy; 0x7Euy |])
    check "w8-flat-variant-over-max-rejected" (
        cabiFlatType (mkLargeVar (maxCabiVariantCases + 1) (fun _ -> None)) = Err Inval)

    let var100 =
        mkLargeVar 100 (fun i ->
            if i = 0 then None
            elif i = 99 then Some CabiU64
            else Some CabiU32)
    checkExactFlatRT "w8-rt-variant-100-unit" var100 (CValVariant (0, None))
    checkExactFlatRT "w8-rt-variant-100-mid" var100 (CValVariant (75, Some (CValU32 0xCAFEBABEu)))
    checkExactFlatRT "w8-rt-variant-100-last" var100 (CValVariant (99, Some (CValU64 0x1122334455667788UL)))

    // Flat tuple length cap still enforced cleanly (32 * 5 > 128)
    let hugeTuple = CabiTuple (Array.create 32 (CabiTuple [| CabiU32; CabiU32; CabiU32; CabiU32; CabiU32 |]))
    check "w8-flat-tuple-over-128-overflow" (cabiFlatType hugeTuple = Err Overflow)

    // Real component binary signature validation: tuple<option<u64>, u32> MUST match [i32; i64; i32] -> i64
    let mkNestedTupleSigComp (paramTypes: byte list) =
        let m =
            buildWasm [ funcType paramTypes [ i64t ] ] [] [ 0 ] 0 0
                [ expFunc "f" 0 ] [ codeBody [] (opLocalGet 1) ] []
        buildComponent [
            compCoreModSec m
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [ compAliasCoreExport 0x00uy 0 "f" ]
            compTypeSec [
                [| 0x6Buy; 0x77uy |]                                                  // type 0: option<u64>
                compTupleType [ [| 0x00uy |]; [| 0x79uy |] ]                          // type 1: tuple<option<u64>, u32>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "t"; [| 0x01uy; 0x00uy; 0x77uy |] ]
            ]
            compCanonSec [ compCanonLift 0 [] 2 ]
            compExportSec [ compExport false "f" 0x01uy 0 ]
        ]
    check "w8-comp-sig-nested-opt-exact-ok" (
        let h = createHost emptyCapabilities
        match instantiateComponent h (mkNestedTupleSigComp [ i32t; i64t; i32t ]) 10000 1 with
        | Ok lc ->
            (callComponentExportTyped lc "f"
                [| CValTuple [| CValOption (Some (CValU64 0x0102030405060708UL)); CValU32 9u |] |] 5000) =
                Ok (Some (CValU64 0x0102030405060708UL))
        | Err _ -> false)
    check "w8-comp-sig-nested-opt-wrong-rejected" (
        let h = createHost emptyCapabilities
        match instantiateComponent h (mkNestedTupleSigComp [ i32t; i32t; i32t ]) 10000 1 with Err Inval -> true | _ -> false)

    // --- D. transferHandlesInValueWithUndo early rejection for CValVariant (ci, None) when payload is Some _ ---
    let varNoneComp =
        let logicMod =
            buildWasm
                [ funcType [ i32t ] []                                                // 0: drop
                  funcType [ i32t ] [ i32t ]                                          // 1: new / rep
                  funcType [ i32t; i32t; i32t ] [ i32t ] ]                            // 2: take(own, tag, payload) -> rep
                [ impFunc "r" "drop" 0; impFunc "r" "new" 1; impFunc "r" "rep" 1 ]
                [ 2 ] 0 0
                [ expFunc "take" 3 ]
                [ codeBody [ (1, i32t) ] (cat [
                      opLocalGet 0; opCall 2; opLocalSet 3
                      opLocalGet 0; opCall 0
                      opLocalGet 1;
                      [| 0x04uy; 0x40uy |];
                          opLocalGet 2; opCall 0
                      [| 0x0Buy |]
                      opLocalGet 3
                  ]) ]
                []
        buildComponent [
            compTypeSec [
                compTypeResource i32t None                                            // type 0: R
                [| 0x69uy; 0x00uy |]                                                  // type 1: own<R>
                compVariantType [ ("empty", None); ("own", Some [| 0x01uy |]) ]       // type 2: v
                cat [ [| 0x40uy; 0x02uy |]; wasmName "a"; [| 0x01uy |]; wasmName "b"; [| 0x02uy; 0x00uy; 0x79uy |] ]
            ]
            compCanonSec [
                compCanonResourceNew 0                                                // coreFunc 0
                compCanonResourceDrop 0                                               // coreFunc 1
                compCanonResourceRep 0                                                // coreFunc 2
            ]
            compCoreInstSec [
                compCoreInstFromExports [ ("drop", 0x00uy, 1); ("new", 0x00uy, 0); ("rep", 0x00uy, 2) ]
            ]
            compCoreModSec logicMod
            compCoreInstSec [ compCoreInstInstantiate 0 [ ("r", 0) ] ]
            compAliasSec [ compAliasCoreExport 0x00uy 1 "take" ]                      // coreFunc 3
            compCanonSec [ compCanonLift 3 [] 3 ]
            compExportSec [ compExport false "take" 0x01uy 0 ]
        ]
    let hVN = createHost emptyCapabilities
    match instantiateComponent hVN varNoneComp 20000 1 with
    | Err e -> check (sprintf "w8-var-none-inst (%A)" e) false
    | Ok lc ->
        // Component type 0 (first resource allocated on hVN) gets ResourceTypeId = 1.
        // Passing a live own<R> in param 0 guarantees param 0 transfers cleanly and that
        // Err Inval comes strictly from transferHandlesInValueWithUndo rejecting param 1
        // (and atomically rolling back param 0's transfer!).
        let liveH = match guestResourceNew hVN 0 1 7777L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w8-xfer-var-none-on-some-rejected" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValVariant (1, None) |] 5000 = Err Inval
            && guestResourceRep hVN 0 1 liveH = Ok 7777L)
        check "w8-xfer-var-oob-none-rejected" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValVariant (2, None) |] 5000 = Err Inval
            && guestResourceRep hVN 0 1 liveH = Ok 7777L)
        check "w8-xfer-var-neg-none-rejected" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValVariant (-1, None) |] 5000 = Err Inval
            && guestResourceRep hVN 0 1 liveH = Ok 7777L)
        check "w8-xfer-var-unit-none-ok" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValVariant (0, None) |] 5000 = Ok (Some (CValU32 7777u))
            && activeGuestResourceCount hVN = 0)
        // Also verify payload-less variant passed inside a single-arg call returning Err Inval directly
        let liveH2 = match guestResourceNew hVN 0 1 8888L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w8-xfer-var-none-rollback-clean" (
            liveH2 > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH2; CValVariant (1, None) |] 5000 = Err Inval
            && guestResourceRep hVN 0 1 liveH2 = Ok 8888L
            && guestResourceDrop hVN 0 1 liveH2 = Ok ()
            && activeGuestResourceCount hVN = 0)

// ============================================================================
// 26. Wave 9: O(depth) needsMem/hasHandle variant cursors, result None/Some
//     mismatch rollback, and static CanonLower/CanonLift/Import sig checks
// ============================================================================

let testWave9 () =
    // --- A. cabiNeedsMem & cabiHasHandle O(depth) CabiVariant index-cursor ---
    let var300NoMemOrHandle =
        CabiVariant (Array.init 300 (fun i -> { Name = sprintf "c%d" i; Payload = Some CabiU32 }))
    let var300TailString =
        CabiVariant (Array.init 300 (fun i -> { Name = sprintf "c%d" i; Payload = Some (if i = 299 then CabiString else CabiU32) }))
    let var300TailList =
        CabiVariant (Array.init 300 (fun i -> { Name = sprintf "c%d" i; Payload = Some (if i = 299 then CabiList CabiU32 else CabiU32) }))
    let var300TailOwn =
        CabiVariant (Array.init 300 (fun i -> { Name = sprintf "c%d" i; Payload = Some (if i = 299 then CabiOwn 1 else CabiU32) }))
    let var300TailBorrow =
        CabiVariant (Array.init 300 (fun i -> { Name = sprintf "c%d" i; Payload = Some (if i = 299 then CabiBorrow 1 else CabiU32) }))
    let var300TailListOwn =
        CabiVariant (Array.init 300 (fun i -> { Name = sprintf "c%d" i; Payload = Some (if i = 299 then CabiList (CabiOwn 1) else CabiU32) }))

    check "w9-needs-mem-300-case-none-false" (not (cabiNeedsMem var300NoMemOrHandle))
    check "w9-needs-mem-300-case-tail-string-true" (cabiNeedsMem var300TailString)
    check "w9-needs-mem-300-case-tail-list-true" (cabiNeedsMem var300TailList)
    check "w9-needs-mem-list-u32-true" (cabiNeedsMem (CabiList CabiU32))
    check "w9-needs-mem-compounds-true" (
        cabiNeedsMem CabiString
        && cabiNeedsMem (CabiOption CabiString)
        && cabiNeedsMem (CabiResult (Some CabiString, None))
        && cabiNeedsMem (CabiResult (None, Some (CabiList CabiU8)))
        && cabiNeedsMem (CabiTuple [| CabiU32; CabiString |])
        && cabiNeedsMem (CabiRecord [| { Name = "x"; Ty = CabiList CabiU32 } |]))

    check "w9-has-handle-300-case-none-false" (not (cabiHasHandle var300NoMemOrHandle))
    check "w9-has-handle-300-case-tail-own-true" (cabiHasHandle var300TailOwn)
    check "w9-has-handle-300-case-tail-borrow-true" (cabiHasHandle var300TailBorrow)
    check "w9-has-handle-300-case-tail-list-own-true" (cabiHasHandle var300TailListOwn)
    check "w9-has-handle-list-u32-false" (not (cabiHasHandle (CabiList CabiU32)))
    check "w9-has-handle-compounds-true" (
        cabiHasHandle (CabiOwn 1)
        && cabiHasHandle (CabiBorrow 1)
        && cabiHasHandle (CabiList (CabiOwn 1))
        && cabiHasHandle (CabiOption (CabiBorrow 1))
        && cabiHasHandle (CabiResult (Some (CabiOwn 1), Some CabiU32))
        && cabiHasHandle (CabiResult (Some CabiU32, Some (CabiOwn 1)))
        && cabiHasHandle (CabiTuple [| CabiU32; CabiOwn 1 |])
        && cabiHasHandle (CabiRecord [| { Name = "h"; Ty = CabiBorrow 1 } |]))

    let varMaxNoMemOrHandle =
        CabiVariant (Array.init maxCabiVariantCases (fun i -> { Name = sprintf "k%d" i; Payload = Some CabiU32 }))
    let varMaxTailString =
        CabiVariant (Array.init maxCabiVariantCases (fun i ->
            { Name = sprintf "k%d" i; Payload = Some (if i = maxCabiVariantCases - 1 then CabiString else CabiU32) }))
    let varMaxTailOwn =
        CabiVariant (Array.init maxCabiVariantCases (fun i ->
            { Name = sprintf "k%d" i; Payload = Some (if i = maxCabiVariantCases - 1 then CabiOwn 1 else CabiU32) }))
    check "w9-needs-mem-max-cases-no-false-overflow" (not (cabiNeedsMem varMaxNoMemOrHandle))
    check "w9-needs-mem-max-cases-tail-string-true" (cabiNeedsMem varMaxTailString)
    check "w9-has-handle-max-cases-no-false-overflow" (not (cabiHasHandle varMaxNoMemOrHandle))
    check "w9-has-handle-max-cases-tail-own-true" (cabiHasHandle varMaxTailOwn)

    let mutable deepScalarW9 = CabiU32
    for _ = 1 to maxCabiDepth + 1 do
        deepScalarW9 <- CabiOption deepScalarW9
    check "w9-needs-mem-over-depth-fails-closed" (cabiNeedsMem deepScalarW9)
    check "w9-has-handle-over-depth-fails-closed" (cabiHasHandle deepScalarW9)

    // --- B. transferHandlesInValueWithUndo early rejection for result None/Some mismatches ---
    let mkResMismatchComp (resTypeDef: byte[]) =
        let logicMod =
            buildWasm
                [ funcType [ i32t ] []                                                // 0: drop
                  funcType [ i32t ] [ i32t ]                                          // 1: new / rep
                  funcType [ i32t; i32t; i32t ] [ i32t ] ]                            // 2: take(own, tag, payload) -> rep
                [ impFunc "r" "drop" 0; impFunc "r" "new" 1; impFunc "r" "rep" 1 ]
                [ 2 ] 0 0
                [ expFunc "take" 3 ]
                [ codeBody [ (1, i32t) ] (cat [
                      opLocalGet 0; opCall 2; opLocalSet 3
                      opLocalGet 0; opCall 0
                      opLocalGet 1;
                      [| 0x04uy; 0x40uy |];
                          opLocalGet 2;
                          [| 0x04uy; 0x40uy |];
                              opLocalGet 2; opCall 0;
                          [| 0x0Buy |];
                      [| 0x0Buy |]
                      opLocalGet 3
                  ]) ]
                []
        buildComponent [
            compTypeSec [
                compTypeResource i32t None                                            // type 0: R
                [| 0x69uy; 0x00uy |]                                                  // type 1: own<R>
                resTypeDef                                                            // type 2: result<..., ...>
                cat [ [| 0x40uy; 0x02uy |]; wasmName "a"; [| 0x01uy |]; wasmName "b"; [| 0x02uy; 0x00uy; 0x79uy |] ]
            ]
            compCanonSec [
                compCanonResourceNew 0                                                // coreFunc 0
                compCanonResourceDrop 0                                               // coreFunc 1
                compCanonResourceRep 0                                                // coreFunc 2
            ]
            compCoreInstSec [
                compCoreInstFromExports [ ("drop", 0x00uy, 1); ("new", 0x00uy, 0); ("rep", 0x00uy, 2) ]
            ]
            compCoreModSec logicMod
            compCoreInstSec [ compCoreInstInstantiate 0 [ ("r", 0) ] ]
            compAliasSec [ compAliasCoreExport 0x00uy 1 "take" ]                      // coreFunc 3
            compCanonSec [ compCanonLift 3 [] 3 ]
            compExportSec [ compExport false "take" 0x01uy 0 ]
        ]

    // result<own<R>, u32>
    let hRM1 = createHost emptyCapabilities
    match instantiateComponent hRM1 (mkResMismatchComp [| 0x6Auy; 0x01uy; 0x01uy; 0x01uy; 0x79uy |]) 20000 1 with
    | Err e -> check (sprintf "w9-res-mismatch-inst1 (%A)" e) false
    | Ok lc ->
        let liveH = match guestResourceNew hRM1 0 1 1111L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w9-xfer-res-ok-none-on-some-own-rejected" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValResultOk None |] 5000 = Err Inval
            && guestResourceRep hRM1 0 1 liveH = Ok 1111L)
        check "w9-xfer-res-err-none-on-some-u32-rejected" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValResultErr None |] 5000 = Err Inval
            && guestResourceRep hRM1 0 1 liveH = Ok 1111L)
        let payH = match guestResourceNew hRM1 0 1 2222L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w9-xfer-res-ok-some-own-positive" (
            liveH > 0 && payH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValResultOk (Some (CValOwn payH)) |] 5000 = Ok (Some (CValU32 1111u))
            && activeGuestResourceCount hRM1 = 1)
        revokeAll hRM1
        check "w9-xfer-res-ok-none-cleanup" (activeGuestResourceCount hRM1 = 0)

    // result<u32, own<R>>
    let hRM2 = createHost emptyCapabilities
    match instantiateComponent hRM2 (mkResMismatchComp [| 0x6Auy; 0x01uy; 0x79uy; 0x01uy; 0x01uy |]) 20000 1 with
    | Err e -> check (sprintf "w9-res-mismatch-inst2 (%A)" e) false
    | Ok lc ->
        let liveH = match guestResourceNew hRM2 0 1 3333L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w9-xfer-res-ok-none-on-some-u32-rejected" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValResultOk None |] 5000 = Err Inval
            && guestResourceRep hRM2 0 1 liveH = Ok 3333L)
        check "w9-xfer-res-err-none-on-some-own-rejected" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValResultErr None |] 5000 = Err Inval
            && guestResourceRep hRM2 0 1 liveH = Ok 3333L)
        let payH = match guestResourceNew hRM2 0 1 4444L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w9-xfer-res-err-some-own-positive" (
            liveH > 0 && payH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValResultErr (Some (CValOwn payH)) |] 5000 = Ok (Some (CValU32 3333u))
            && activeGuestResourceCount hRM2 = 0)

    // result<_, own<R>> and result<own<R>> (symmetric Some on None branch + valid None positive controls)
    let hRM3 = createHost emptyCapabilities
    match instantiateComponent hRM3 (mkResMismatchComp [| 0x6Auy; 0x00uy; 0x01uy; 0x01uy |]) 20000 1 with
    | Err e -> check (sprintf "w9-res-mismatch-inst3 (%A)" e) false
    | Ok lc ->
        let liveH = match guestResourceNew hRM3 0 1 5555L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w9-xfer-res-ok-some-on-none-rejected" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValResultOk (Some (CValU32 9u)) |] 5000 = Err Inval
            && guestResourceRep hRM3 0 1 liveH = Ok 5555L)
        check "w9-xfer-res-ok-none-on-none-positive" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValResultOk None |] 5000 = Ok (Some (CValU32 5555u))
            && activeGuestResourceCount hRM3 = 0)

    let hRM4 = createHost emptyCapabilities
    match instantiateComponent hRM4 (mkResMismatchComp [| 0x6Auy; 0x01uy; 0x01uy; 0x00uy |]) 20000 1 with
    | Err e -> check (sprintf "w9-res-mismatch-inst4 (%A)" e) false
    | Ok lc ->
        let liveH = match guestResourceNew hRM4 0 1 6666L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w9-xfer-res-err-some-on-none-rejected" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValResultErr (Some (CValU32 9u)) |] 5000 = Err Inval
            && guestResourceRep hRM4 0 1 liveH = Ok 6666L)
        check "w9-xfer-res-err-none-on-none-positive" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValResultErr None |] 5000 = Ok (Some (CValU32 6666u))
            && activeGuestResourceCount hRM4 = 0)

    // --- C. Static wasmTypesMatch on CanonLower / CanonLift-over-Lowered / DeclImport ---
    let mkReLiftComp (reLiftTypeDef: byte[] list) (reLiftTypeIdx: int) (withMemOpt: bool) =
        let m =
            if withMemOpt then
                buildWasm [ funcType [ i32t ] [ i32t ] ] [] [ 0 ] 1 1
                    [ expMem "memory" 0; expFunc "f" 0 ] [ codeBody [] (cat [ opLocalGet 0; opI32Const 1; opI32Add ]) ] []
            else
                buildWasm [ funcType [ i32t ] [ i32t ] ] [] [ 0 ] 0 0
                    [ expFunc "f" 0 ] [ codeBody [] (cat [ opLocalGet 0; opI32Const 1; opI32Add ]) ] []
        let aliasItems =
            if withMemOpt then [ compAliasCoreExport 0x00uy 0 "f"; compAliasCoreExport 0x02uy 0 "memory" ]
            else [ compAliasCoreExport 0x00uy 0 "f" ]
        let liftOpts = if withMemOpt then [ compCanonOptMem 0 ] else []
        buildComponent [
            compCoreModSec m
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec aliasItems                                                   // coreFunc 0 (+ optional coreMem 0)
            compTypeSec (
                [ cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x00uy; 0x79uy |] ] ] // type 0: (u32) -> u32
                @ reLiftTypeDef
            )
            compCanonSec [ compCanonLift 0 [] 0 ]                                     // compFunc 0
            compCanonSec [ compCanonLower 0 [] ]                                      // coreFunc 1
            compCanonSec [ compCanonLift 1 liftOpts reLiftTypeIdx ]                   // compFunc 1
            compExportSec [ compExport false "g" 0x01uy 1 ]
        ]

    check "w9-relift-matching-sig-ok" (
        let h = createHost emptyCapabilities
        match instantiateComponent h (mkReLiftComp [] 0 false) 10000 1 with
        | Ok lc -> callComponentExportTyped lc "g" [| CValU32 41u |] 5000 = Ok (Some (CValU32 42u))
        | Err _ -> false)
    check "w9-relift-wrong-core-sig-rejected" (
        let h = createHost emptyCapabilities
        let badSig = cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x77uy; 0x00uy; 0x77uy |] ] // (u64) -> u64
        match instantiateComponent h (mkReLiftComp [ badSig ] 1 false) 10000 1 with Err Inval -> true | _ -> false)
    check "w9-relift-indirect-result-mismatch-rejected" (
        let h = createHost emptyCapabilities
        let tupTy = [| 0x6Euy; 0x02uy; 0x79uy; 0x79uy |]                             // tuple<u32, u32>
        // (u32) -> tuple<u32, u32> has expectedCoreSig _ false = [i32]->[i32], matching lifted core sig,
        // but expectedCoreSig _ true = [i32,i32]->[], mismatching the lowered core sig [i32]->[i32]!
        let badSig = cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x00uy; 0x01uy |] ]
        match instantiateComponent h (mkReLiftComp [ tupTy; badSig ] 2 true) 10000 1 with Err Inval -> true | _ -> false)

    // Nested component importing a lifted LCompFuncLift with matching vs mismatched CompFuncSig
    let mkChildImportLowerComp (impFnTypeDef: byte[]) (impCoreParam: byte) (impCoreRet: byte) =
        let provMod =
            buildWasm [ funcType [ i32t ] [ i32t ] ] [] [ 0 ] 0 0
                [ expFunc "inc" 0 ] [ codeBody [] (cat [ opLocalGet 0; opI32Const 1; opI32Add ]) ] []
        let childCore =
            buildWasm
                [ funcType [ impCoreParam ] [ impCoreRet ] ]
                [ impFunc "env" "inc" 0 ]
                [ 0 ] 0 0
                [ expFunc "run" 1 ]
                [ codeBody [] (cat [ opLocalGet 0; opCall 0 ]) ] []
        let childComp =
            buildComponent [
                compTypeSec [ impFnTypeDef ]                                          // type 0
                compImportSec [ compImportFunc false "inc" 0 ]                        // compFunc 0
                compCanonSec [ compCanonLower 0 [] ]                                  // coreFunc 0
                compCoreInstSec [ compCoreInstFromExports [ ("inc", 0x00uy, 0) ] ]    // coreInst 0
                compCoreModSec childCore
                compCoreInstSec [ compCoreInstInstantiate 0 [ ("env", 0) ] ]          // coreInst 1
                compAliasSec [ compAliasCoreExport 0x00uy 1 "run" ]                   // coreFunc 1
                compCanonSec [ compCanonLift 1 [] 0 ]                                 // compFunc 1
                compExportSec [ compExport false "run" 0x01uy 1 ]
            ]
        buildComponent [
            compCoreModSec provMod
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [ compAliasCoreExport 0x00uy 0 "inc" ]
            compTypeSec [ cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x00uy; 0x79uy |] ] ]
            compCanonSec [ compCanonLift 0 [] 0 ]                                     // compFunc 0: (u32) -> u32
            compNestedSec childComp
            compInstSec [ compInstInstantiate 0 [ ("inc", 0x01uy, None, 0) ] ]
            compAliasSec [ compAliasExport 0x01uy 0 "run" ]
            compExportSec [ compExport false "run" 0x01uy 1 ]
        ]

    check "w9-child-import-lower-matching-sig-ok" (
        let h = createHost emptyCapabilities
        let u32Fn = cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x00uy; 0x79uy |] ]
        match instantiateComponent h (mkChildImportLowerComp u32Fn i32t i32t) 10000 1 with
        | Ok lc -> callComponentExportTyped lc "run" [| CValU32 9u |] 5000 = Ok (Some (CValU32 10u))
        | Err _ -> false)
    check "w9-child-import-lower-mismatched-sig-rejected" (
        let h = createHost emptyCapabilities
        let u64Fn = cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x77uy; 0x00uy; 0x77uy |] ]
        match instantiateComponent h (mkChildImportLowerComp u64Fn i64t i64t) 10000 1 with
        | Err Inval -> true
        | _ -> false)

// ============================================================================
// 27. Wave 10: lowerCallArgs own<T> rollback, nested opt/list<result>, LCompFuncHost sig checks
// ============================================================================

let testWave10 () =
    // --- A. own<T> rollback when sibling string / list / option lowering fails in execLinkedCompFuncTyped ---
    let mkBumpReallocMod (failAlloc: bool) =
        let reallocBody =
            if failAlloc then
                codeBody [] (opI32Const 65536) // out-of-bounds offset -> Err Fault
            else
                codeBody [ (1, i32t) ] (cat [
                    opI32Const 1024; opI32Load 0; opLocalTee 4;
                    opI32Const 1024; opLocalGet 4; opLocalGet 3; opI32Add; opI32Const 15; opI32Add; opI32Const -16; [| 0x71uy |];
                    opI32Store 0
                ])
        buildWasm
            [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]
            [] [ 0 ] 1 1
            [ expMem "memory" 0; expFunc "cabi_realloc" 0 ]
            [ reallocBody ]
            [ dataSeg 1024 [| 0x00uy; 0x08uy; 0x00uy; 0x00uy |] ] // initial bump ptr = 2048

    // Helper building a component exporting `take(a: own<R>, b: <siblingTyDef>) -> u32`
    // where `b` flattens to `(ptr, len)` (2 i32s for string/list) or `(tag, val)` (2 i32s for option).
    let mkSiblingLowerComp (failAlloc: bool) (siblingTypeDef: byte[]) (siblingUsesMem: bool) (isOptionRes: bool) =
        let coreTakeMod =
            buildWasm
                [ funcType [ i32t ] []                                                // 0: drop
                  funcType [ i32t ] [ i32t ]                                          // 1: rep
                  funcType [ i32t; i32t; i32t ] [ i32t ] ]                            // 2: take(own, b0, b1) -> rep
                [ impFunc "r" "drop" 0; impFunc "r" "rep" 1 ]
                [ 2 ] 0 0
                [ expFunc "take" 2 ]
                [ codeBody [ (1, i32t) ] (cat [
                      opLocalGet 0; opCall 1; opLocalSet 3
                      opLocalGet 0; opCall 0
                      opLocalGet 3
                  ]) ]
                []
        let coreTakeOptResMod =
            buildWasm
                [ funcType [ i32t ] []                                                // 0: drop
                  funcType [ i32t ] [ i32t ]                                          // 1: rep
                  funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]                      // 2: take(own, optTag, resTag, payload) -> rep
                [ impFunc "r" "drop" 0; impFunc "r" "rep" 1 ]
                [ 2 ] 0 0
                [ expFunc "take" 2 ]
                [ codeBody [ (1, i32t) ] (cat [
                      opLocalGet 0; opCall 1; opLocalSet 4;
                      opLocalGet 0; opCall 0;
                      opLocalGet 1;
                      [| 0x04uy; 0x40uy |];
                          opLocalGet 2; [| 0x45uy |];
                          [| 0x04uy; 0x40uy |];
                              opLocalGet 3; opCall 0;
                          [| 0x0Buy |];
                      [| 0x0Buy |];
                      opLocalGet 4
                  ]) ]
                []
        let coreTakeListResMod =
            buildWasm
                [ funcType [ i32t ] []                                                // 0: drop
                  funcType [ i32t ] [ i32t ]                                          // 1: rep
                  funcType [ i32t; i32t; i32t ] [ i32t ] ]                            // 2: take(own, ptr, len) -> rep
                [ impFunc "r" "drop" 0; impFunc "r" "rep" 1; impFunc "m" "load32" 1 ]
                [ 2 ] 0 0
                [ expFunc "take" 3 ]
                [ codeBody [ (2, i32t) ] (cat [
                      opLocalGet 0; opCall 1; opLocalSet 3;
                      opLocalGet 0; opCall 0;
                      opI32Const 0; opLocalSet 4;
                      [| 0x03uy; 0x40uy |]; // loop
                          opLocalGet 4; opLocalGet 2; [| 0x48uy |]; // i < len
                          [| 0x04uy; 0x40uy |];
                              // elem addr = ptr + i*8; tag byte at +0, payload at +4
                              opLocalGet 1; opLocalGet 4; opI32Const 8; [| 0x6Cuy |]; opI32Add; opCall 2; opI32Const 0xFF; [| 0x71uy |]; [| 0x45uy |];
                              [| 0x04uy; 0x40uy |];
                                  opLocalGet 1; opLocalGet 4; opI32Const 8; [| 0x6Cuy |]; opI32Add; opI32Const 4; opI32Add; opCall 2; opCall 0;
                              [| 0x0Buy |];
                              opLocalGet 4; opI32Const 1; opI32Add; opLocalSet 4;
                              [| 0x0Cuy; 0x01uy |];
                          [| 0x0Buy |];
                      [| 0x0Buy |];
                      opLocalGet 3
                  ]) ]
                []
        let memHelperMod =
            buildWasm
                [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ]
                  funcType [ i32t ] [ i32t ] ]
                [] [ 0; 1 ] 1 1
                [ expMem "memory" 0; expFunc "cabi_realloc" 0; expFunc "load32" 1 ]
                [ codeBody [ (1, i32t) ] (cat [
                      opI32Const 1024; opI32Load 0; opLocalTee 4;
                      opI32Const 1024; opLocalGet 4; opLocalGet 3; opI32Add; opI32Const 15; opI32Add; opI32Const -16; [| 0x71uy |];
                      opI32Store 0
                  ])
                  codeBody [] (cat [ opLocalGet 0; opI32Load 0 ]) ]
                [ dataSeg 1024 [| 0x00uy; 0x08uy; 0x00uy; 0x00uy |] ]
        if isOptionRes then
            // option<result<own<R>, u32>>
            buildComponent [
                compTypeSec [
                    compTypeResource i32t None                                        // type 0: R
                    [| 0x69uy; 0x00uy |]                                              // type 1: own<R>
                    [| 0x6Auy; 0x01uy; 0x01uy; 0x01uy; 0x79uy |]                      // type 2: result<own<R>, u32>
                    [| 0x6Buy; 0x02uy |]                                              // type 3: option<result<own<R>, u32>>
                    cat [ [| 0x40uy; 0x02uy |]; wasmName "a"; [| 0x01uy |]; wasmName "b"; [| 0x03uy; 0x00uy; 0x79uy |] ]
                ]
                compCanonSec [ compCanonResourceDrop 0; compCanonResourceRep 0 ]
                compCoreInstSec [ compCoreInstFromExports [ ("drop", 0x00uy, 0); ("rep", 0x00uy, 1) ] ]
                compCoreModSec coreTakeOptResMod
                compCoreInstSec [ compCoreInstInstantiate 0 [ ("r", 0) ] ]
                compAliasSec [ compAliasCoreExport 0x00uy 1 "take" ]
                compCanonSec [ compCanonLift 2 [] 4 ]
                compExportSec [ compExport false "take" 0x01uy 0 ]
            ]
        elif siblingTypeDef = [| 0x70uy; 0x02uy |] then
            // list<result<own<R>, u32>>
            buildComponent [
                compCoreModSec memHelperMod                                           // coreMod 0
                compCoreInstSec [ compCoreInstInstantiate 0 [] ]                      // coreInst 0
                compAliasSec [
                    compAliasCoreExport 0x02uy 0 "memory"                             // coreMem 0
                    compAliasCoreExport 0x00uy 0 "cabi_realloc"                       // coreFunc 0
                    compAliasCoreExport 0x00uy 0 "load32"                             // coreFunc 1
                ]
                compTypeSec [
                    compTypeResource i32t None                                        // type 0: R
                    [| 0x69uy; 0x00uy |]                                              // type 1: own<R>
                    [| 0x6Auy; 0x01uy; 0x01uy; 0x01uy; 0x79uy |]                      // type 2: result<own<R>, u32>
                    [| 0x70uy; 0x02uy |]                                              // type 3: list<result<own<R>, u32>>
                    cat [ [| 0x40uy; 0x02uy |]; wasmName "a"; [| 0x01uy |]; wasmName "b"; [| 0x03uy; 0x00uy; 0x79uy |] ]
                ]
                compCanonSec [ compCanonResourceDrop 0; compCanonResourceRep 0 ]      // coreFunc 2, 3
                compCoreInstSec [
                    compCoreInstFromExports [ ("drop", 0x00uy, 2); ("rep", 0x00uy, 3) ]
                    compCoreInstFromExports [ ("load32", 0x00uy, 1) ]
                ]
                compCoreModSec coreTakeListResMod                                     // coreMod 1
                compCoreInstSec [ compCoreInstInstantiate 1 [ ("r", 1); ("m", 2) ] ]  // coreInst 3
                compAliasSec [ compAliasCoreExport 0x00uy 3 "take" ]                  // coreFunc 4
                compCanonSec [ compCanonLift 4 [ compCanonOptMem 0; compCanonOptRealloc 0 ] 4 ]
                compExportSec [ compExport false "take" 0x01uy 0 ]
            ]
        elif siblingUsesMem then
            buildComponent [
                compCoreModSec (mkBumpReallocMod failAlloc)                           // coreMod 0
                compCoreInstSec [ compCoreInstInstantiate 0 [] ]                      // coreInst 0
                compAliasSec [
                    compAliasCoreExport 0x02uy 0 "memory"                             // coreMem 0
                    compAliasCoreExport 0x00uy 0 "cabi_realloc"                       // coreFunc 0
                ]
                compTypeSec [
                    compTypeResource i32t None                                        // type 0: R
                    [| 0x69uy; 0x00uy |]                                              // type 1: own<R>
                    siblingTypeDef                                                    // type 2
                    cat [ [| 0x40uy; 0x02uy |]; wasmName "a"; [| 0x01uy |]; wasmName "b"; [| 0x02uy; 0x00uy; 0x79uy |] ]
                ]
                compCanonSec [ compCanonResourceDrop 0; compCanonResourceRep 0 ]      // coreFunc 1, 2
                compCoreInstSec [ compCoreInstFromExports [ ("drop", 0x00uy, 1); ("rep", 0x00uy, 2) ] ]
                compCoreModSec coreTakeMod                                            // coreMod 1
                compCoreInstSec [ compCoreInstInstantiate 1 [ ("r", 1) ] ]            // coreInst 2
                compAliasSec [ compAliasCoreExport 0x00uy 2 "take" ]                  // coreFunc 3
                compCanonSec [ compCanonLift 3 [ compCanonOptMem 0; compCanonOptRealloc 0 ] 3 ]
                compExportSec [ compExport false "take" 0x01uy 0 ]
            ]
        else
            buildComponent [
                compTypeSec [
                    compTypeResource i32t None                                        // type 0: R
                    [| 0x69uy; 0x00uy |]                                              // type 1: own<R>
                    siblingTypeDef                                                    // type 2
                    cat [ [| 0x40uy; 0x02uy |]; wasmName "a"; [| 0x01uy |]; wasmName "b"; [| 0x02uy; 0x00uy; 0x79uy |] ]
                ]
                compCanonSec [ compCanonResourceDrop 0; compCanonResourceRep 0 ]      // coreFunc 0, 1
                compCoreInstSec [ compCoreInstFromExports [ ("drop", 0x00uy, 0); ("rep", 0x00uy, 1) ] ]
                compCoreModSec coreTakeMod                                            // coreMod 0
                compCoreInstSec [ compCoreInstInstantiate 0 [ ("r", 0) ] ]            // coreInst 1
                compAliasSec [ compAliasCoreExport 0x00uy 1 "take" ]                  // coreFunc 2
                compCanonSec [ compCanonLift 2 [] 3 ]
                compExportSec [ compExport false "take" 0x01uy 0 ]
            ]

    // 1. Sibling string lowering failure (invalid UTF-8 surrogate) rolls back own<R>
    let hStr = createHost emptyCapabilities
    match instantiateComponent hStr (mkSiblingLowerComp false [| 0x73uy |] true false) 20000 1 with
    | Err e -> check (sprintf "w10-str-rollback-inst (%A)" e) false
    | Ok lc ->
        let liveH = match guestResourceNew hStr 0 1 1111L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w10-own-rollback-on-bad-utf8-string" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValString (string (char 0xD800)) |] 5000 = Err Inval
            && guestResourceRep hStr 0 1 liveH = Ok 1111L
            && activeGuestResourceCount hStr = 1)
        check "w10-own-good-string-positive" (
            callComponentExportTyped lc "take" [| CValOwn liveH; CValString "ok" |] 5000 = Ok (Some (CValU32 1111u))
            && activeGuestResourceCount hStr = 0)

    // 2. Sibling string lowering failure (cabi_realloc returns out-of-bounds 65536) rolls back own<R>
    let hRealloc = createHost emptyCapabilities
    match instantiateComponent hRealloc (mkSiblingLowerComp true [| 0x73uy |] true false) 20000 1 with
    | Err e -> check (sprintf "w10-realloc-rollback-inst (%A)" e) false
    | Ok lc ->
        let liveH = match guestResourceNew hRealloc 0 1 1234L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w10-own-rollback-on-string-realloc-fault" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValString "hello" |] 5000 = Err Fault
            && guestResourceRep hRealloc 0 1 liveH = Ok 1234L
            && activeGuestResourceCount hRealloc = 1)
        revokeAll hRealloc

    // 3. Sibling list<u32> lowering failure (bad element type) rolls back own<R>
    let hList = createHost emptyCapabilities
    match instantiateComponent hList (mkSiblingLowerComp false [| 0x70uy; 0x79uy |] true false) 20000 1 with
    | Err e -> check (sprintf "w10-list-rollback-inst (%A)" e) false
    | Ok lc ->
        let liveH = match guestResourceNew hList 0 1 2222L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w10-own-rollback-on-bad-list-elem" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValList [| CValU32 1u; CValString "bad" |] |] 5000 = Err Inval
            && guestResourceRep hList 0 1 liveH = Ok 2222L
            && activeGuestResourceCount hList = 1)
        check "w10-own-good-list-positive" (
            callComponentExportTyped lc "take" [| CValOwn liveH; CValList [| CValU32 1u; CValU32 2u |] |] 5000 = Ok (Some (CValU32 2222u))
            && activeGuestResourceCount hList = 0)

    // 4. Sibling option<u32> lowering failure (mismatched payload) rolls back own<R>
    let hOpt = createHost emptyCapabilities
    match instantiateComponent hOpt (mkSiblingLowerComp false [| 0x6Buy; 0x79uy |] false false) 20000 1 with
    | Err e -> check (sprintf "w10-opt-rollback-inst (%A)" e) false
    | Ok lc ->
        let liveH = match guestResourceNew hOpt 0 1 3333L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w10-own-rollback-on-bad-option-payload" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValOption (Some (CValBool true)) |] 5000 = Err Inval
            && guestResourceRep hOpt 0 1 liveH = Ok 3333L
            && activeGuestResourceCount hOpt = 1)
        check "w10-own-good-option-positive" (
            callComponentExportTyped lc "take" [| CValOwn liveH; CValOption (Some (CValU32 7u)) |] 5000 = Ok (Some (CValU32 3333u))
            && activeGuestResourceCount hOpt = 0)

    // 5. Sibling option<char> lowering failure (invalid Unicode scalar) rolls back own<R>
    let hChar = createHost emptyCapabilities
    match instantiateComponent hChar (mkSiblingLowerComp false [| 0x6Buy; 0x74uy |] false false) 20000 1 with
    | Err e -> check (sprintf "w10-optchar-rollback-inst (%A)" e) false
    | Ok lc ->
        let liveH = match guestResourceNew hChar 0 1 4444L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w10-own-rollback-on-bad-option-char-scalar" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValOption (Some (CValChar 0xD800u)) |] 5000 = Err Inval
            && guestResourceRep hChar 0 1 liveH = Ok 4444L
            && activeGuestResourceCount hChar = 1)
        check "w10-own-good-option-char-positive" (
            callComponentExportTyped lc "take" [| CValOwn liveH; CValOption (Some (CValChar (uint32 'Z'))) |] 5000 = Ok (Some (CValU32 4444u))
            && activeGuestResourceCount hChar = 0)

    // --- B. Nested option<result<own<R>, u32>> & list<result<own<R>, u32>> mismatch rejection & atomic rollback ---
    let hOptRes = createHost emptyCapabilities
    match instantiateComponent hOptRes (mkSiblingLowerComp false [||] false true) 20000 1 with
    | Err e -> check (sprintf "w10-opt-res-inst (%A)" e) false
    | Ok lc ->
        let liveH = match guestResourceNew hOptRes 0 1 5555L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w10-nested-opt-res-ok-none-rejected" (
            liveH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValOption (Some (CValResultOk None)) |] 5000 = Err Inval
            && guestResourceRep hOptRes 0 1 liveH = Ok 5555L
            && activeGuestResourceCount hOptRes = 1)
        check "w10-nested-opt-res-err-none-rejected" (
            callComponentExportTyped lc "take" [| CValOwn liveH; CValOption (Some (CValResultErr None)) |] 5000 = Err Inval
            && guestResourceRep hOptRes 0 1 liveH = Ok 5555L
            && activeGuestResourceCount hOptRes = 1)
        let payH = match guestResourceNew hOptRes 0 1 5556L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w10-nested-opt-res-some-ok-own-positive" (
            payH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValOption (Some (CValResultOk (Some (CValOwn payH)))) |] 5000 = Ok (Some (CValU32 5555u))
            && activeGuestResourceCount hOptRes = 0)
        let liveH2 = match guestResourceNew hOptRes 0 1 5557L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w10-nested-opt-res-none-positive" (
            liveH2 > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH2; CValOption None |] 5000 = Ok (Some (CValU32 5557u))
            && activeGuestResourceCount hOptRes = 0)

    let hListRes = createHost emptyCapabilities
    match instantiateComponent hListRes (mkSiblingLowerComp false [| 0x70uy; 0x02uy |] true false) 20000 1 with
    | Err e -> check (sprintf "w10-list-res-inst (%A)" e) false
    | Ok lc ->
        let liveH = match guestResourceNew hListRes 0 1 6666L ResDtorNone with Ok x -> x | Err _ -> -1
        let elemH = match guestResourceNew hListRes 0 1 6667L ResDtorNone with Ok x -> x | Err _ -> -1
        check "w10-nested-list-res-ok-none-atomic-rollback" (
            liveH > 0 && elemH > 0
            && callComponentExportTyped lc "take" [| CValOwn liveH; CValList [| CValResultOk (Some (CValOwn elemH)); CValResultOk None |] |] 5000 = Err Inval
            && guestResourceRep hListRes 0 1 liveH = Ok 6666L
            && guestResourceRep hListRes 0 1 elemH = Ok 6667L
            && activeGuestResourceCount hListRes = 2)
        check "w10-nested-list-res-err-none-atomic-rollback" (
            callComponentExportTyped lc "take" [| CValOwn liveH; CValList [| CValResultOk (Some (CValOwn elemH)); CValResultErr None |] |] 5000 = Err Inval
            && guestResourceRep hListRes 0 1 liveH = Ok 6666L
            && guestResourceRep hListRes 0 1 elemH = Ok 6667L
            && activeGuestResourceCount hListRes = 2)
        check "w10-nested-list-res-valid-positive" (
            callComponentExportTyped lc "take" [| CValOwn liveH; CValList [| CValResultOk (Some (CValOwn elemH)); CValResultErr (Some (CValU32 9u)) |] |] 5000 = Ok (Some (CValU32 6666u))
            && activeGuestResourceCount hListRes = 0)

    // --- C. LCompFuncHost signature checks in CanonLift/CanonLower & re-exported imported core func ---
    let rngCaps = { emptyCapabilities with Rng = Some (deterministicRng 0x12345678UL) }
    let stdoutCaps = { emptyCapabilities with Stdout = Some (createCaptureSink 64) }
    let u64NullFn = [| 0x40uy; 0x00uy; 0x00uy; 0x77uy |]                               // () -> u64
    let u32ToU32Fn = cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x00uy; 0x79uy |] ] // (u32) -> u32
    let u64ToU64Fn = cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x77uy; 0x00uy; 0x77uy |] ] // (u64) -> u64
    let writeSigFn = cat [ [| 0x40uy; 0x02uy |]; wasmName "p"; [| 0x79uy |]; wasmName "l"; [| 0x79uy; 0x00uy; 0x79uy |] ]

    // Direct compImportFunc -> CanonLower validates host core type!
    let mkHostLowerComp (name: string) (sigDef: byte[]) =
        buildComponent [
            compTypeSec [ sigDef ]
            compImportSec [ compImportFunc false name 0 ]
            compCanonSec [ compCanonLower 0 [] ]
        ]
    check "w10-host-lower-rng-matching-ok" (
        match instantiateComponent (createHost rngCaps) (mkHostLowerComp "wasi:random/random#get-random-u64" u64NullFn) 10000 1 with
        | Ok _ -> true | Err _ -> false)
    check "w10-host-lower-rng-mismatched-rejected" (
        match instantiateComponent (createHost rngCaps) (mkHostLowerComp "wasi:random/random#get-random-u64" u32ToU32Fn) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w10-host-lower-stdout-matching-ok" (
        match instantiateComponent (createHost stdoutCaps) (mkHostLowerComp "wasi:cli/stdout#write" writeSigFn) 10000 1 with
        | Ok _ -> true | Err _ -> false)
    check "w10-host-lower-stdout-mismatched-rejected" (
        match instantiateComponent (createHost stdoutCaps) (mkHostLowerComp "wasi:cli/stdout#write" u64ToU64Fn) 10000 1 with
        | Err Inval -> true | _ -> false)

    // Re-exported imported host core function -> CanonLift -> CanonLower -> re-CanonLift
    let mkReexpHostComp (liftSigDef: byte[]) (reLiftSigDef: byte[] option) =
        let reexpHostMod =
            buildWasm [ funcType [] [ i64t ] ] [ impFunc "wasi:random/random" "get-random-u64" 0 ] [] 0 0 [ expFunc "rng" 0 ] [] []
        let baseParts = [
            compCoreModSec reexpHostMod
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [ compAliasCoreExport 0x00uy 0 "rng" ]
            compTypeSec (match reLiftSigDef with Some r -> [ liftSigDef; r ] | None -> [ liftSigDef ])
            compCanonSec [ compCanonLift 0 [] 0 ]                                     // compFunc 0: LCompFuncHost
            compCanonSec [ compCanonLower 0 [] ]                                      // coreFunc 1
        ]
        let extra =
            match reLiftSigDef with
            | Some _ -> [ compCanonSec [ compCanonLift 1 [] 1 ] ]
            | None -> []
        buildComponent (baseParts @ extra)

    check "w10-reexp-host-lift-matching-ok" (
        match instantiateComponent (createHost rngCaps) (mkReexpHostComp u64NullFn None) 10000 1 with
        | Ok _ -> true | Err _ -> false)
    check "w10-reexp-host-lift-mismatched-rejected" (
        match instantiateComponent (createHost rngCaps) (mkReexpHostComp u32ToU32Fn None) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w10-reexp-host-relift-matching-ok" (
        match instantiateComponent (createHost rngCaps) (mkReexpHostComp u64NullFn (Some u64NullFn)) 10000 1 with
        | Ok _ -> true | Err _ -> false)
    check "w10-reexp-host-relift-mismatched-rejected" (
        match instantiateComponent (createHost rngCaps) (mkReexpHostComp u64NullFn (Some u32ToU32Fn)) 10000 1 with
        | Err Inval -> true | _ -> false)

    // Re-exported imported core function (module-to-module re-export) -> CanonLift -> CanonLower
    let mkReexpCoreModComp (liftSigDefs: byte[] list) (liftTypeIdx: int) (lowerOpts: byte[] list) (consumerParam: byte option) =
        let provMod =
            buildWasm [ funcType [ i32t ] [ i32t ] ] [] [ 0 ] 1 1
                [ expMem "memory" 0; expFunc "f" 0 ] [ codeBody [] (cat [ opLocalGet 0; opI32Const 1; opI32Add ]) ] []
        let reexpMod =
            buildWasm [ funcType [ i32t ] [ i32t ] ] [ impFunc "env" "f" 0 ] [] 0 0
                [ expFunc "f" 0 ] [] []
        let baseParts = [
            compCoreModSec provMod                                                    // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]                          // coreInst 0
            compCoreModSec reexpMod                                                   // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("env", 0) ] ]              // coreInst 1
            compAliasSec [ compAliasCoreExport 0x00uy 1 "f"; compAliasCoreExport 0x02uy 0 "memory" ]
            compTypeSec liftSigDefs
            compCanonSec [ compCanonLift 0 [ compCanonOptMem 0 ] liftTypeIdx ]        // compFunc 0
            compCanonSec [ compCanonLower 0 lowerOpts ]                               // coreFunc 1
        ]
        match consumerParam with
        | None ->
            buildComponent (baseParts @ [ compExportSec [ compExport false "g" 0x01uy 0 ] ])
        | Some cp ->
            let consumerMod =
                buildWasm [ funcType [ cp ] [ cp ] ] [ impFunc "env" "g" 0 ] [ 0 ] 0 0
                    [ expFunc "run" 1 ] [ codeBody [] (cat [ opLocalGet 0; opCall 0 ]) ] []
            buildComponent (baseParts @ [
                compCoreInstSec [ compCoreInstFromExports [ ("g", 0x00uy, 1) ] ]      // coreInst 2
                compCoreModSec consumerMod                                            // coreMod 2
                compCoreInstSec [ compCoreInstInstantiate 2 [ ("env", 2) ] ]          // coreInst 3
                compAliasSec [ compAliasCoreExport 0x00uy 3 "run" ]                   // coreFunc 2
                compCanonSec [ compCanonLift 2 [] 0 ]                                 // compFunc 1
                compExportSec [ compExport false "run" 0x01uy 1 ]
            ])

    check "w10-reexp-core-lower-matching-ok" (
        match instantiateComponent (createHost emptyCapabilities) (mkReexpCoreModComp [ u32ToU32Fn ] 0 [] (Some i32t)) 10000 1 with
        | Ok lc -> callComponentExportTyped lc "run" [| CValU32 41u |] 5000 = Ok (Some (CValU32 42u))
        | Err _ -> false)
    check "w10-reexp-core-lift-mismatched-rejected" (
        match instantiateComponent (createHost emptyCapabilities) (mkReexpCoreModComp [ u64ToU64Fn ] 0 [] None) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w10-reexp-core-lower-missing-mem-rejected" (
        let tupTy = [| 0x6Euy; 0x02uy; 0x79uy; 0x79uy |]
        let indFn = cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x00uy; 0x00uy |] ]
        match instantiateComponent (createHost emptyCapabilities) (mkReexpCoreModComp [ tupTy; indFn ] 1 [] None) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w10-reexp-core-lower-consumer-sig-mismatch-rejected" (
        match instantiateComponent (createHost emptyCapabilities) (mkReexpCoreModComp [ u32ToU32Fn ] 0 [] (Some i64t)) 10000 1 with
        | Err Inval -> true | _ -> false)

// ============================================================================
// 27b. Wave 11: DeclCoreInstance re-export sig checks, DeclAlias BindTypedBridge
//      rejection, and end-to-end runWithTypedBridgesWithMode own<T> rollback
// ============================================================================

let testWave11 () =
    let compExportCoreFunc (name: string) (idx: int) : byte[] =
        cat [ [| 0x00uy |]; wasmName name; [| 0x00uy; 0x00uy |]; lebU32 (uint32 idx); [| 0x00uy |] ]
    let compImportTypeSubRes (name: string) : byte[] =
        cat [ compName false name; [| 0x03uy; 0x01uy |] ]
    let rngCaps = { emptyCapabilities with Rng = Some (deterministicRng 0x1111UL) }
    let u32ToU32Fn = cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x00uy; 0x79uy |] ]
    let strToU32Fn = cat [ [| 0x40uy; 0x01uy |]; wasmName "s"; [| 0x73uy; 0x00uy; 0x79uy |] ]

    let mkBumpReallocMod (failAlloc: bool) =
        let reallocBody =
            if failAlloc then
                codeBody [] (opI32Const 65536) // out-of-bounds offset -> Err Fault
            else
                codeBody [ (1, i32t) ] (cat [
                    opI32Const 1024; opI32Load 0; opLocalTee 4;
                    opI32Const 1024; opLocalGet 4; opLocalGet 3; opI32Add; opI32Const 15; opI32Add; opI32Const -16; [| 0x71uy |];
                    opI32Store 0
                ])
        buildWasm
            [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]
            [] [ 0 ] 1 1
            [ expMem "memory" 0; expFunc "cabi_realloc" 0 ]
            [ reallocBody ]
            [ dataSeg 1024 [| 0x00uy; 0x08uy; 0x00uy; 0x00uy |] ] // initial bump ptr = 2048

    // --- A. Task 1: DeclCoreInstance direct re-export signature checks ---

    // 1. BindCoreFunc re-exported directly from LCoreInstModule
    let mkDirectReexpCoreFunc (consumerParams: byte list) (consumerResults: byte list) =
        let provMod =
            buildWasm [ funcType [ i32t ] [ i32t ] ] [] [ 0 ] 0 0
                [ expFunc "f" 0 ]
                [ codeBody [] (cat [ opLocalGet 0; opI32Const 1; opI32Add ]) ] []
        let reexpMod =
            buildWasm [ funcType [ i32t ] [ i32t ] ] [ impFunc "env" "f" 0 ] [] 0 0
                [ expFunc "f" 0 ] [] []
        let consumerMod =
            buildWasm [ funcType consumerParams consumerResults ] [ impFunc "env" "f" 0 ] [ 0 ] 0 0
                [ expFunc "run" 1 ]
                [ codeBody [] (cat [ opLocalGet 0; opCall 0 ]) ] []
        buildComponent [
            compCoreModSec provMod                                        // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]              // coreInst 0
            compCoreModSec reexpMod                                       // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("env", 0) ] ]  // coreInst 1
            compCoreModSec consumerMod                                    // coreMod 2
            compCoreInstSec [ compCoreInstInstantiate 2 [ ("env", 1) ] ]  // coreInst 2
            compAliasSec [ compAliasCoreExport 0x00uy 2 "run" ]           // coreFunc 0
            compTypeSec [ u32ToU32Fn ]                                    // type 0
            compCanonSec [ compCanonLift 0 [] 0 ]                         // compFunc 0
            compExportSec [ compExport false "run" 0x01uy 0 ]
        ]

    check "w11-reexp-corefunc-direct-match-ok" (
        match instantiateComponent (createHost emptyCapabilities) (mkDirectReexpCoreFunc [ i32t ] [ i32t ]) 10000 1 with
        | Ok lc -> callComponentExportTyped lc "run" [| CValU32 41u |] 5000 = Ok (Some (CValU32 42u))
        | Err _ -> false)
    check "w11-reexp-corefunc-direct-mismatch-rejected" (
        match instantiateComponent (createHost emptyCapabilities) (mkDirectReexpCoreFunc [ i64t ] [ i64t ]) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w11-reexp-corefunc-direct-arity-mismatch-rejected" (
        let provMod =
            buildWasm [ funcType [ i32t ] [ i32t ] ] [] [ 0 ] 0 0
                [ expFunc "f" 0 ] [ codeBody [] (opLocalGet 0) ] []
        let reexpMod =
            buildWasm [ funcType [ i32t ] [ i32t ] ] [ impFunc "env" "f" 0 ] [] 0 0
                [ expFunc "f" 0 ] [] []
        let consumerMod =
            buildWasm [ funcType [ i32t; i32t ] [ i32t ] ] [ impFunc "env" "f" 0 ] [ 0 ] 0 0
                [ expFunc "run" 1 ] [ codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opCall 0 ]) ] []
        let comp =
            buildComponent [
                compCoreModSec provMod
                compCoreInstSec [ compCoreInstInstantiate 0 [] ]
                compCoreModSec reexpMod
                compCoreInstSec [ compCoreInstInstantiate 1 [ ("env", 0) ] ]
                compCoreModSec consumerMod
                compCoreInstSec [ compCoreInstInstantiate 2 [ ("env", 1) ] ]
            ]
        match instantiateComponent (createHost emptyCapabilities) comp 10000 1 with
        | Err Inval -> true | _ -> false)

    // 2. BindHost re-exported directly from LCoreInstModule
    let mkDirectReexpHost (consumerResults: byte list) =
        let reexpMod =
            buildWasm [ funcType [] [ i64t ] ] [ impFunc "wasi:random/random" "get-random-u64" 0 ] [] 0 0
                [ expFunc "rng" 0 ] [] []
        let consumerMod =
            buildWasm [ funcType [] consumerResults ] [ impFunc "env" "rng" 0 ] [ 0 ] 0 0
                [ expFunc "run" 1 ] [ codeBody [] (opCall 0) ] []
        buildComponent [
            compCoreModSec reexpMod                                       // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]              // coreInst 0
            compCoreModSec consumerMod                                    // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("env", 0) ] ]  // coreInst 1
            compAliasSec [ compAliasCoreExport 0x00uy 1 "run" ]           // coreFunc 0
            compExportSec [ compExportCoreFunc "run" 0 ]
        ]

    check "w11-reexp-host-direct-match-ok" (
        match instantiateComponent (createHost rngCaps) (mkDirectReexpHost [ i64t ]) 10000 1 with
        | Ok lc ->
            match callComponentExport lc "run" [||] 5000 with
            | Ok _ -> true | Err _ -> false
        | Err _ -> false)
    check "w11-reexp-host-direct-mismatch-rejected" (
        match instantiateComponent (createHost rngCaps) (mkDirectReexpHost [ i32t ]) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w11-reexp-host-direct-ungranted-rejected" (
        match instantiateComponent (createHost emptyCapabilities) (mkDirectReexpHost [ i64t ]) 10000 1 with
        | Err NoSys -> true | _ -> false)

    // 3. BindResourceOp re-exported directly from LCoreInstModule
    let mkDirectReexpResOp (newParam: byte) (dropResults: byte list) =
        let reexpMod =
            buildWasm [ funcType [ i32t ] [ i32t ]; funcType [ i32t ] [] ]
                [ impFunc "r" "new" 0; impFunc "r" "drop" 1 ] [] 0 0
                [ expFunc "new" 0; expFunc "drop" 1 ] [] []
        let consumerMod =
            buildWasm
                [ funcType [ newParam ] [ i32t ]
                  funcType [ i32t ] dropResults
                  funcType [ i32t ] [ i32t ] ]
                [ impFunc "r" "new" 0; impFunc "r" "drop" 1 ] [ 2 ] 0 0
                [ expFunc "roundtrip" 2 ]
                [ codeBody [ (1, i32t) ] (cat [ opLocalGet 0; opCall 0; opLocalTee 1; opCall 1; opLocalGet 1 ]) ] []
        buildComponent [
            compTypeSec [ compTypeResource i32t None ]                    // type 0: R
            compCanonSec [ compCanonResourceNew 0; compCanonResourceDrop 0 ] // coreFunc 0, 1
            compCoreInstSec [ compCoreInstFromExports [ ("new", 0x00uy, 0); ("drop", 0x00uy, 1) ] ] // coreInst 0
            compCoreModSec reexpMod                                       // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [ ("r", 0) ] ]    // coreInst 1
            compCoreModSec consumerMod                                    // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("r", 1) ] ]    // coreInst 2
            compAliasSec [ compAliasCoreExport 0x00uy 2 "roundtrip" ]     // coreFunc 2
            compExportSec [ compExportCoreFunc "roundtrip" 2 ]
        ]

    check "w11-reexp-resop-direct-match-ok" (
        let host = createHost emptyCapabilities
        match instantiateComponent host (mkDirectReexpResOp i32t []) 10000 1 with
        | Ok lc ->
            match callComponentExport lc "roundtrip" [| 77L |] 5000 with
            | Ok r -> r.ReturnValue > 0L && activeGuestResourceCount host = 0
            | Err _ -> false
        | Err _ -> false)
    check "w11-reexp-resop-new-direct-mismatch-rejected" (
        match instantiateComponent (createHost emptyCapabilities) (mkDirectReexpResOp i64t []) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w11-reexp-resop-drop-direct-mismatch-rejected" (
        match instantiateComponent (createHost emptyCapabilities) (mkDirectReexpResOp i32t [ i32t ]) 10000 1 with
        | Err Inval -> true | _ -> false)

    // 4. BindTypedBridge re-exported directly from LCoreInstModule (+ Task 2 DeclAlias test)
    let mkReexpTypedBridgeComp (consumerParams: byte list) (consumerResults: byte list) (aliasBridge: bool) =
        let calleeMod =
            buildWasm
                [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ]
                  funcType [ i32t; i32t ] [ i32t ] ]
                [] [ 0; 1 ] 1 1
                [ expMem "memory" 0; expFunc "cabi_realloc" 0; expFunc "str_len" 1 ]
                [ codeBody [ (1, i32t) ] (cat [
                      opI32Const 1024; opI32Load 0; opLocalTee 4;
                      opI32Const 1024; opLocalGet 4; opLocalGet 3; opI32Add; opI32Const 15; opI32Add; opI32Const -16; [| 0x71uy |];
                      opI32Store 0
                  ])
                  codeBody [] (opLocalGet 1) ]
                [ dataSeg 1024 [| 0x00uy; 0x08uy; 0x00uy; 0x00uy |] ]
        let reexpMod =
            buildWasm [ funcType [ i32t; i32t ] [ i32t ] ] [ impFunc "env" "str_len" 0 ] [] 0 0
                [ expFunc "str_len" 0 ] [] []
        let callerMemMod = mkBumpReallocMod false
        let consumerMod =
            buildWasm
                [ funcType consumerParams consumerResults
                  funcType [ i32t ] [ i32t ] ]
                [ impFunc "env" "str_len" 0 ] [ 1 ] 0 0
                [ expFunc "run" 1 ]
                [ codeBody [] (cat [ opI32Const 0; opLocalGet 0; opCall 0 ]) ] []
        let baseParts = [
            compCoreModSec calleeMod                                      // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]              // coreInst 0
            compAliasSec [
                compAliasCoreExport 0x02uy 0 "memory"                     // coreMem 0
                compAliasCoreExport 0x00uy 0 "cabi_realloc"               // coreFunc 0
                compAliasCoreExport 0x00uy 0 "str_len"                    // coreFunc 1
            ]
            compTypeSec [ strToU32Fn ]                                    // type 0: (string) -> u32
            compCanonSec [ compCanonLift 1 [ compCanonOptMem 0; compCanonOptRealloc 0 ] 0 ] // compFunc 0
            compCoreModSec callerMemMod                                   // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 1 [] ]              // coreInst 1
            compAliasSec [
                compAliasCoreExport 0x02uy 1 "memory"                     // coreMem 1
                compAliasCoreExport 0x00uy 1 "cabi_realloc"               // coreFunc 2
            ]
            compCanonSec [ compCanonLower 0 [ compCanonOptMem 1; compCanonOptRealloc 2 ] ] // coreFunc 3
            compCoreInstSec [ compCoreInstFromExports [ ("str_len", 0x00uy, 3) ] ] // coreInst 2
            compCoreModSec reexpMod                                       // coreMod 2
            compCoreInstSec [ compCoreInstInstantiate 2 [ ("env", 2) ] ]  // coreInst 3
        ]
        if aliasBridge then
            buildComponent (baseParts @ [
                compAliasSec [ compAliasCoreExport 0x00uy 3 "str_len" ]   // coreFunc 4 (MUST reject!)
                compExportSec [ compExportCoreFunc "str_len" 4 ]
            ])
        else
            buildComponent (baseParts @ [
                compCoreModSec consumerMod                                // coreMod 3
                compCoreInstSec [ compCoreInstInstantiate 3 [ ("env", 3) ] ] // coreInst 4
                compAliasSec [ compAliasCoreExport 0x00uy 4 "run" ]       // coreFunc 4
                compExportSec [ compExportCoreFunc "run" 4 ]
            ])

    check "w11-reexp-bridge-direct-match-ok" (
        match instantiateComponent (createHost emptyCapabilities) (mkReexpTypedBridgeComp [ i32t; i32t ] [ i32t ] false) 10000 1 with
        | Ok lc ->
            match callComponentExport lc "run" [| 5L |] 20000 with
            | Ok r -> r.ReturnValue = 5L
            | Err _ -> false
        | Err _ -> false)
    check "w11-reexp-bridge-direct-mismatch-rejected" (
        match instantiateComponent (createHost emptyCapabilities) (mkReexpTypedBridgeComp [ i32t ] [ i32t ] false) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w11-reexp-bridge-direct-result-mismatch-rejected" (
        match instantiateComponent (createHost emptyCapabilities) (mkReexpTypedBridgeComp [ i32t; i32t ] [ i64t ] false) 10000 1 with
        | Err Inval -> true | _ -> false)

    // --- B. Task 2: DeclAlias on BindTypedBridge re-export rejected cleanly ---
    check "w11-alias-reexp-bridge-rejected" (
        match instantiateComponent (createHost emptyCapabilities) (mkReexpTypedBridgeComp [ i32t; i32t ] [ i32t ] true) 10000 1 with
        | Err Inval -> true | _ -> false)

    // --- C. Task 3: End-to-end trampoline rollback on mid-bridge lowerCallArgs failure ---
    // Cross-owner (root owner 0 -> nested callee owner 1) typed bridge:
    //   take(b: borrow<R>, o: own<R>, s: string) -> u32
    // When callee's cabi_realloc returns OOB (65536), liftCallArgs succeeds on valid "hi",
    // transferCallArgsHandlesWithUndo borrows b and transfers o to owner 1, then lowerCallArgs
    // fails on s -> runWithTypedBridgesWithMode MUST roll back o to owner 0 and release b.
    let mkTrampolineRollbackComp (calleeFailAlloc: bool) (invalidUtf8: bool) =
        let calleeMemMod = mkBumpReallocMod calleeFailAlloc
        let calleeCoreMod =
            buildWasm
                [ funcType [ i32t ] [ i32t ]                                          // 0: rep
                  funcType [ i32t ] []                                                // 1: drop
                  funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]                      // 2: take(bh, oh, ptr, len) -> rep
                [ impFunc "r" "rep" 0; impFunc "r" "drop" 1 ]
                [ 2 ] 0 0
                [ expFunc "take" 2 ]
                [ codeBody [ (1, i32t) ] (cat [
                      opLocalGet 1; opCall 0; opLocalSet 4;
                      opLocalGet 1; opCall 1;
                      opLocalGet 0; opCall 0; opI32Const 1000; [| 0x6Cuy |]; opLocalGet 4; opI32Add
                  ]) ]
                []
        let calleeChild =
            buildComponent [
                compImportSec [ compImportTypeSubRes "r" ]                            // type 0: R (from root)
                compTypeSec [
                    [| 0x68uy; 0x00uy |]                                              // type 1: borrow<R>
                    [| 0x69uy; 0x00uy |]                                              // type 2: own<R>
                    cat [ [| 0x40uy; 0x03uy |]                                        // type 3: (b: borrow<R>, o: own<R>, s: string) -> u32
                          wasmName "b"; [| 0x01uy |]
                          wasmName "o"; [| 0x02uy |]
                          wasmName "s"; [| 0x73uy |]
                          [| 0x00uy; 0x79uy |] ]
                ]
                compCanonSec [ compCanonResourceRep 0; compCanonResourceDrop 0 ]      // coreFunc 0, 1
                compCoreInstSec [ compCoreInstFromExports [ ("rep", 0x00uy, 0); ("drop", 0x00uy, 1) ] ] // coreInst 0
                compCoreModSec calleeMemMod                                           // coreMod 0
                compCoreInstSec [ compCoreInstInstantiate 0 [] ]                      // coreInst 1
                compAliasSec [
                    compAliasCoreExport 0x02uy 1 "memory"                             // coreMem 0
                    compAliasCoreExport 0x00uy 1 "cabi_realloc"                       // coreFunc 2
                ]
                compCoreModSec calleeCoreMod                                          // coreMod 1
                compCoreInstSec [ compCoreInstInstantiate 1 [ ("r", 0) ] ]            // coreInst 2
                compAliasSec [ compAliasCoreExport 0x00uy 2 "take" ]                  // coreFunc 3
                compCanonSec [ compCanonLift 3 [ compCanonOptMem 0; compCanonOptRealloc 2 ] 3 ] // compFunc 0
                compExportSec [ compExport false "take" 0x01uy 0 ]
            ]
        let callerStrBytes = if invalidUtf8 then [| 0xFFuy; 0xFEuy |] else [| byte 'h'; byte 'i' |]
        let callerMemMod =
            buildWasm
                [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]
                [] [ 0 ] 1 1
                [ expMem "memory" 0; expFunc "cabi_realloc" 0 ]
                [ codeBody [ (1, i32t) ] (cat [
                      opI32Const 1024; opI32Load 0; opLocalTee 4;
                      opI32Const 1024; opLocalGet 4; opLocalGet 3; opI32Add; opI32Const 15; opI32Add; opI32Const -16; [| 0x71uy |];
                      opI32Store 0
                  ]) ]
                [ dataSeg 0 callerStrBytes
                  dataSeg 1024 [| 0x00uy; 0x08uy; 0x00uy; 0x00uy |] ]
        let callerMod =
            buildWasm
                [ funcType [ i32t ] [ i32t ]                                          // 0: new/rep
                  funcType [ i32t ] []                                                // 1: drop
                  funcType [ i32t; i32t; i32t; i32t ] [ i32t ]                        // 2: env.take
                  funcType [ i32t; i32t ] [ i32t ] ]                                  // 3: call_bridge(bh, oh)
                [ impFunc "r" "new" 0; impFunc "r" "rep" 0; impFunc "r" "drop" 1; impFunc "env" "take" 2 ]
                [ 0; 0; 1; 3 ] 0 0
                [ expFunc "make" 4; expFunc "rep" 5; expFunc "drop" 6; expFunc "call_bridge" 7 ]
                [ codeBody [] (cat [ opLocalGet 0; opCall 0 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 1 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 2 ])
                  codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opI32Const 0; opI32Const 2; opCall 3 ]) ]
                []
        buildComponent [
            compTypeSec [ compTypeResource i32t None ]                                // type 0: R
            compNestedSec calleeChild                                                 // comp 0
            compInstSec [ compInstInstantiate 0 [ ("r", 0x03uy, None, 0) ] ]          // compInst 0
            compAliasSec [ compAliasExport 0x01uy 0 "take" ]                          // compFunc 0
            compCoreModSec callerMemMod                                               // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]                          // coreInst 0
            compAliasSec [
                compAliasCoreExport 0x02uy 0 "memory"                                 // coreMem 0
                compAliasCoreExport 0x00uy 0 "cabi_realloc"                           // coreFunc 0
            ]
            compCanonSec [
                compCanonLower 0 [ compCanonOptMem 0; compCanonOptRealloc 0 ]         // coreFunc 1
                compCanonResourceNew 0                                                // coreFunc 2
                compCanonResourceRep 0                                                // coreFunc 3
                compCanonResourceDrop 0                                               // coreFunc 4
            ]
            compCoreInstSec [
                compCoreInstFromExports [ ("take", 0x00uy, 1) ]                       // coreInst 1
                compCoreInstFromExports [ ("new", 0x00uy, 2); ("rep", 0x00uy, 3); ("drop", 0x00uy, 4) ] // coreInst 2
            ]
            compCoreModSec callerMod                                                  // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("env", 1); ("r", 2) ] ]    // coreInst 3
            compAliasSec [
                compAliasCoreExport 0x00uy 3 "make"                                   // coreFunc 5
                compAliasCoreExport 0x00uy 3 "rep"                                    // coreFunc 6
                compAliasCoreExport 0x00uy 3 "drop"                                   // coreFunc 7
                compAliasCoreExport 0x00uy 3 "call_bridge"                            // coreFunc 8
            ]
            compExportSec [
                compExportCoreFunc "make" 5
                compExportCoreFunc "rep" 6
                compExportCoreFunc "drop" 7
                compExportCoreFunc "call_bridge" 8
            ]
        ]

    check "w11-trampoline-bridge-pos-control" (
        let host = createHost emptyCapabilities
        match instantiateComponent host (mkTrampolineRollbackComp false false) 10000 1 with
        | Err _ -> false
        | Ok lc ->
            match callComponentExport lc "make" [| 111L |] 5000, callComponentExport lc "make" [| 222L |] 5000 with
            | Ok r1, Ok r2 ->
                let h1 = int r1.ReturnValue
                let h2 = int r2.ReturnValue
                let callRes = callComponentExport lc "call_bridge" [| int64 h1; int64 h2 |] 50000
                let resOk = match callRes with Ok r -> r.ReturnValue = 111222L | Err _ -> false
                let h2Gone = match callComponentExport lc "rep" [| int64 h2 |] 5000 with Err BadF -> true | _ -> false
                let h1Free = guestResourceBorrowCount host h1 = Ok 0
                let drop1Ok = match callComponentExport lc "drop" [| int64 h1 |] 5000 with Ok _ -> true | Err _ -> false
                resOk && h2Gone && h1Free && drop1Ok && activeGuestResourceCount host = 0
            | _ -> false)

    check "w11-trampoline-bridge-lower-fail-rollback-own-and-borrow" (
        let host = createHost emptyCapabilities
        match instantiateComponent host (mkTrampolineRollbackComp true false) 10000 1 with
        | Err _ -> false
        | Ok lc ->
            match callComponentExport lc "make" [| 111L |] 5000, callComponentExport lc "make" [| 222L |] 5000 with
            | Ok r1, Ok r2 ->
                let h1 = int r1.ReturnValue
                let h2 = int r2.ReturnValue
                let callRes = callComponentExport lc "call_bridge" [| int64 h1; int64 h2 |] 50000
                let failOk = callRes = Err Fault
                let countIntact = activeGuestResourceCount host = 2
                let h2StillLive = match callComponentExport lc "rep" [| int64 h2 |] 5000 with Ok r -> r.ReturnValue = 222L | Err _ -> false
                let h1StillLive = match callComponentExport lc "rep" [| int64 h1 |] 5000 with Ok r -> r.ReturnValue = 111L | Err _ -> false
                let h1Unborrowed = guestResourceBorrowCount host h1 = Ok 0
                let h2Unborrowed = guestResourceBorrowCount host h2 = Ok 0
                let dropBothOk =
                    (match callComponentExport lc "drop" [| int64 h1 |] 5000 with Ok _ -> true | Err _ -> false)
                    && (match callComponentExport lc "drop" [| int64 h2 |] 5000 with Ok _ -> true | Err _ -> false)
                failOk && countIntact && h2StillLive && h1StillLive && h1Unborrowed && h2Unborrowed && dropBothOk && activeGuestResourceCount host = 0
            | _ -> false)

    check "w11-trampoline-bridge-lift-utf8-fail-intact" (
        let host = createHost emptyCapabilities
        match instantiateComponent host (mkTrampolineRollbackComp false true) 10000 1 with
        | Err _ -> false
        | Ok lc ->
            match callComponentExport lc "make" [| 333L |] 5000, callComponentExport lc "make" [| 444L |] 5000 with
            | Ok r1, Ok r2 ->
                let h1 = int r1.ReturnValue
                let h2 = int r2.ReturnValue
                let callRes = callComponentExport lc "call_bridge" [| int64 h1; int64 h2 |] 50000
                let failOk = callRes = Err Inval
                let h2Live = match callComponentExport lc "rep" [| int64 h2 |] 5000 with Ok r -> r.ReturnValue = 444L | Err _ -> false
                let h1Free = guestResourceBorrowCount host h1 = Ok 0
                failOk && activeGuestResourceCount host = 2 && h2Live && h1Free
            | _ -> false)

    // Multi-own<R> cross-owner rollback across trampoline lowerCallArgs failure
    let mkTrampolineMultiOwnRollbackComp (calleeFailAlloc: bool) =
        let calleeMemMod = mkBumpReallocMod calleeFailAlloc
        let calleeCoreMod =
            buildWasm
                [ funcType [ i32t ] [ i32t ]
                  funcType [ i32t ] []
                  funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]
                [ impFunc "r" "rep" 0; impFunc "r" "drop" 1 ]
                [ 2 ] 0 0
                [ expFunc "take2" 2 ]
                [ codeBody [ (1, i32t) ] (cat [
                      opLocalGet 0; opCall 0; opI32Const 1000; [| 0x6Cuy |];
                      opLocalGet 1; opCall 0; opI32Add; opLocalSet 4;
                      opLocalGet 0; opCall 1;
                      opLocalGet 1; opCall 1;
                      opLocalGet 4
                  ]) ]
                []
        let calleeChild =
            buildComponent [
                compImportSec [ compImportTypeSubRes "r" ]
                compTypeSec [
                    [| 0x69uy; 0x00uy |]                                              // type 1: own<R>
                    cat [ [| 0x40uy; 0x03uy |]
                          wasmName "a"; [| 0x01uy |]
                          wasmName "b"; [| 0x01uy |]
                          wasmName "s"; [| 0x73uy |]
                          [| 0x00uy; 0x79uy |] ]
                ]
                compCanonSec [ compCanonResourceRep 0; compCanonResourceDrop 0 ]
                compCoreInstSec [ compCoreInstFromExports [ ("rep", 0x00uy, 0); ("drop", 0x00uy, 1) ] ]
                compCoreModSec calleeMemMod
                compCoreInstSec [ compCoreInstInstantiate 0 [] ]
                compAliasSec [
                    compAliasCoreExport 0x02uy 1 "memory"
                    compAliasCoreExport 0x00uy 1 "cabi_realloc"
                ]
                compCoreModSec calleeCoreMod
                compCoreInstSec [ compCoreInstInstantiate 1 [ ("r", 0) ] ]
                compAliasSec [ compAliasCoreExport 0x00uy 2 "take2" ]
                compCanonSec [ compCanonLift 3 [ compCanonOptMem 0; compCanonOptRealloc 2 ] 2 ]
                compExportSec [ compExport false "take2" 0x01uy 0 ]
            ]
        let callerMemMod =
            buildWasm
                [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]
                [] [ 0 ] 1 1
                [ expMem "memory" 0; expFunc "cabi_realloc" 0 ]
                [ codeBody [ (1, i32t) ] (cat [
                      opI32Const 1024; opI32Load 0; opLocalTee 4;
                      opI32Const 1024; opLocalGet 4; opLocalGet 3; opI32Add; opI32Const 15; opI32Add; opI32Const -16; [| 0x71uy |];
                      opI32Store 0
                  ]) ]
                [ dataSeg 0 [| byte 'o'; byte 'k' |]
                  dataSeg 1024 [| 0x00uy; 0x08uy; 0x00uy; 0x00uy |] ]
        let callerMod =
            buildWasm
                [ funcType [ i32t ] [ i32t ]
                  funcType [ i32t ] []
                  funcType [ i32t; i32t; i32t; i32t ] [ i32t ]
                  funcType [ i32t; i32t ] [ i32t ] ]
                [ impFunc "r" "new" 0; impFunc "r" "rep" 0; impFunc "r" "drop" 1; impFunc "env" "take2" 2 ]
                [ 0; 0; 1; 3 ] 0 0
                [ expFunc "make" 4; expFunc "rep" 5; expFunc "drop" 6; expFunc "call_bridge" 7 ]
                [ codeBody [] (cat [ opLocalGet 0; opCall 0 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 1 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 2 ])
                  codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opI32Const 0; opI32Const 2; opCall 3 ]) ]
                []
        buildComponent [
            compTypeSec [ compTypeResource i32t None ]
            compNestedSec calleeChild
            compInstSec [ compInstInstantiate 0 [ ("r", 0x03uy, None, 0) ] ]
            compAliasSec [ compAliasExport 0x01uy 0 "take2" ]
            compCoreModSec callerMemMod
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [
                compAliasCoreExport 0x02uy 0 "memory"
                compAliasCoreExport 0x00uy 0 "cabi_realloc"
            ]
            compCanonSec [
                compCanonLower 0 [ compCanonOptMem 0; compCanonOptRealloc 0 ]
                compCanonResourceNew 0
                compCanonResourceRep 0
                compCanonResourceDrop 0
            ]
            compCoreInstSec [
                compCoreInstFromExports [ ("take2", 0x00uy, 1) ]
                compCoreInstFromExports [ ("new", 0x00uy, 2); ("rep", 0x00uy, 3); ("drop", 0x00uy, 4) ]
            ]
            compCoreModSec callerMod
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("env", 1); ("r", 2) ] ]
            compAliasSec [
                compAliasCoreExport 0x00uy 3 "make"
                compAliasCoreExport 0x00uy 3 "rep"
                compAliasCoreExport 0x00uy 3 "drop"
                compAliasCoreExport 0x00uy 3 "call_bridge"
            ]
            compExportSec [
                compExportCoreFunc "make" 5
                compExportCoreFunc "rep" 6
                compExportCoreFunc "drop" 7
                compExportCoreFunc "call_bridge" 8
            ]
        ]

    check "w11-trampoline-multi-own-rollback-on-lower-fail" (
        let host = createHost emptyCapabilities
        match instantiateComponent host (mkTrampolineMultiOwnRollbackComp true) 10000 1 with
        | Err _ -> false
        | Ok lc ->
            match callComponentExport lc "make" [| 55L |] 5000, callComponentExport lc "make" [| 66L |] 5000 with
            | Ok r1, Ok r2 ->
                let h1 = int r1.ReturnValue
                let h2 = int r2.ReturnValue
                let callRes = callComponentExport lc "call_bridge" [| int64 h1; int64 h2 |] 50000
                let failOk = callRes = Err Fault
                let countIntact = activeGuestResourceCount host = 2
                let h1Live = match callComponentExport lc "rep" [| int64 h1 |] 5000 with Ok r -> r.ReturnValue = 55L | Err _ -> false
                let h2Live = match callComponentExport lc "rep" [| int64 h2 |] 5000 with Ok r -> r.ReturnValue = 66L | Err _ -> false
                let dropOk =
                    (match callComponentExport lc "drop" [| int64 h1 |] 5000 with Ok _ -> true | Err _ -> false)
                    && (match callComponentExport lc "drop" [| int64 h2 |] 5000 with Ok _ -> true | Err _ -> false)
                failOk && countIntact && h1Live && h2Live && dropOk && activeGuestResourceCount host = 0
            | _ -> false)

// ============================================================================
// 27c. Wave 12: BindHost resolveCoreFuncBinding sig checks, DeclAlias
//      BindCoreFunc isBridge preservation, and post-lowerCallArgs trampoline
//      rollback (remFuelRef <= 0 & initExecChunkStateWithMode failure)
// ============================================================================

let testWave12 () =
    let compExportCoreFunc (name: string) (idx: int) : byte[] =
        cat [ [| 0x00uy |]; wasmName name; [| 0x00uy; 0x00uy |]; lebU32 (uint32 idx); [| 0x00uy |] ]
    let compImportTypeSubRes (name: string) : byte[] =
        cat [ compName false name; [| 0x03uy; 0x01uy |] ]
    let mkBumpReallocMod (failOob: bool) =
        buildWasm
            [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]
            [] [ 0 ] 1 1
            [ expMem "memory" 0; expFunc "cabi_realloc" 0 ]
            [ codeBody [ (1, i32t) ] (
                if failOob then opI32Const 65536
                else cat [
                    opI32Const 1024; opI32Load 0; opLocalTee 4
                    opI32Const 1024; opLocalGet 4; opLocalGet 3; opI32Add; opI32Const 15; opI32Add; opI32Const -16; [| 0x71uy |]
                    opI32Store 0
                ]
              ) ]
            [ dataSeg 1024 [| 0x00uy; 0x08uy; 0x00uy; 0x00uy |] ]
    let rngCaps = { emptyCapabilities with Rng = Some (deterministicRng 0x2222UL) }
    let u32ToU32Fn = cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x00uy; 0x79uy |] ]
    let u64ToU64Fn = cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x77uy; 0x00uy; 0x77uy |] ]
    let u32ToNullFn = cat [ [| 0x40uy; 0x01uy |]; wasmName "x"; [| 0x79uy; 0x01uy; 0x00uy |] ]

    // --- A. Task 1: BindHost re-export signature checks inside resolveCoreFuncBinding ---
    // 1. LCoreFuncHost aliased from a module re-export -> CoreInstFromExports -> CoreInstInstantiate
    let mkAliasedHostReexp (consumerParams: byte list) (consumerResults: byte list) =
        let reexpMod =
            buildWasm [ funcType [] [ i64t ] ] [ impFunc "wasi:random/random" "get-random-u64" 0 ] [] 0 0
                [ expFunc "rng" 0 ] [] []
        let consumerMod =
            buildWasm [ funcType consumerParams consumerResults ] [ impFunc "env" "rng" 0 ] [ 0 ] 0 0
                [ expFunc "run" 1 ]
                [ codeBody [] (if consumerResults.Length > 0 then opCall 0 else cat [ opCall 0; [| 0x1Auy |] ]) ]
                []
        buildComponent [
            compCoreModSec reexpMod                                                         // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]                                // coreInst 0
            compAliasSec [ compAliasCoreExport 0x00uy 0 "rng" ]                             // coreFunc 0: LCoreFuncHost
            compCoreInstSec [ compCoreInstFromExports [ ("rng", 0x00uy, 0) ] ]              // coreInst 1
            compCoreModSec consumerMod                                                      // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("env", 1) ] ]                    // coreInst 2
            compAliasSec [ compAliasCoreExport 0x00uy 2 "run" ]                             // coreFunc 1
            compExportSec [ compExportCoreFunc "run" 1 ]
        ]

    check "w12-host-reexp-resolve-match-ok" (
        match instantiateComponent (createHost rngCaps) (mkAliasedHostReexp [] [ i64t ]) 10000 1 with
        | Ok lc ->
            match callComponentExport lc "run" [||] 5000 with
            | Ok _ -> true | Err _ -> false
        | Err _ -> false)
    check "w12-host-reexp-resolve-result-mismatch-rejected" (
        match instantiateComponent (createHost rngCaps) (mkAliasedHostReexp [] [ i32t ]) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w12-host-reexp-resolve-param-mismatch-rejected" (
        match instantiateComponent (createHost rngCaps) (mkAliasedHostReexp [ i32t ] [ i64t ]) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w12-host-reexp-resolve-ungranted-rejected" (
        match instantiateComponent (createHost emptyCapabilities) (mkAliasedHostReexp [] [ i64t ]) 10000 1 with
        | Err NoSys -> true | _ -> false)

    // 2. LCoreFuncLowered (LCompFuncHost (iface, field, None)) via DeclImport instance -> AliasExport -> CanonLower -> CoreInstFromExports -> CoreInstInstantiate
    let mkUntypedCompHostLower (consumerParams: byte list) (consumerResults: byte list) =
        let consumerMod =
            buildWasm [ funcType consumerParams consumerResults ] [ impFunc "env" "rng" 0 ] [ 0 ] 0 0
                [ expFunc "run" 1 ]
                [ codeBody [] (if consumerResults.Length > 0 then opCall 0 else cat [ opCall 0; [| 0x1Auy |] ]) ]
                []
        buildComponent [
            compTypeSec [ [| 0x40uy; 0x00uy; 0x01uy; 0x00uy |] ]                             // type 0: func type (unused placeholder for instance import)
            compImportSec [ compImportInst true "wasi:random/random@0.2.0" 0 ]              // compInst 0: LCompInstHost
            compAliasSec [ compAliasExport 0x01uy 0 "get-random-u64" ]                      // compFunc 0: LCompFuncHost (_, _, None)
            compCanonSec [ compCanonLower 0 [] ]                                            // coreFunc 0
            compCoreInstSec [ compCoreInstFromExports [ ("rng", 0x00uy, 0) ] ]              // coreInst 0
            compCoreModSec consumerMod                                                      // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [ ("env", 0) ] ]                    // coreInst 1
            compAliasSec [ compAliasCoreExport 0x00uy 1 "run" ]                             // coreFunc 1
            compExportSec [ compExportCoreFunc "run" 1 ]
        ]

    check "w12-host-lowered-untyped-match-ok" (
        match instantiateComponent (createHost rngCaps) (mkUntypedCompHostLower [] [ i64t ]) 10000 1 with
        | Ok lc ->
            match callComponentExport lc "run" [||] 5000 with
            | Ok _ -> true | Err _ -> false
        | Err _ -> false)
    check "w12-host-lowered-untyped-result-mismatch-rejected" (
        match instantiateComponent (createHost rngCaps) (mkUntypedCompHostLower [] [ i32t ]) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w12-host-lowered-untyped-param-mismatch-rejected" (
        match instantiateComponent (createHost rngCaps) (mkUntypedCompHostLower [ i32t ] [ i64t ]) 10000 1 with
        | Err Inval -> true | _ -> false)

    // --- B. Task 2: DeclAlias (AliasCoreExport) on BindCoreFunc (_, _, true) preserves isBridge semantics ---
    // provMod exports inc(i32) -> i32; CanonLift (flat u32 -> u32) -> CanonLower -> reexpMod imports (BindCoreFunc (_, _, true)) & re-exports "inc"
    // DeclAlias aliases reexpMod."inc" -> LCoreFuncBridgeExport (tw, tf)
    let mkAliasedBridgeBase () =
        let provMod =
            buildWasm [ funcType [ i32t ] [ i32t ] ] [] [ 0 ] 0 0
                [ expFunc "inc" 0 ] [ codeBody [] (cat [ opLocalGet 0; opI32Const 1; opI32Add ]) ] []
        let reexpMod =
            buildWasm [ funcType [ i32t ] [ i32t ] ] [ impFunc "env" "inc" 0 ] [] 0 0
                [ expFunc "inc" 0 ] [] []
        [ compCoreModSec provMod                                                            // coreMod 0
          compCoreInstSec [ compCoreInstInstantiate 0 [] ]                                  // coreInst 0
          compAliasSec [ compAliasCoreExport 0x00uy 0 "inc" ]                               // coreFunc 0
          compTypeSec [ u32ToU32Fn; u64ToU64Fn ]                                            // type 0: (u32)->u32, type 1: (u64)->u64
          compCanonSec [ compCanonLift 0 [] 0 ]                                             // compFunc 0
          compCanonSec [ compCanonLower 0 [] ]                                              // coreFunc 1
          compCoreInstSec [ compCoreInstFromExports [ ("inc", 0x00uy, 1) ] ]                // coreInst 1
          compCoreModSec reexpMod                                                           // coreMod 1
          compCoreInstSec [ compCoreInstInstantiate 1 [ ("env", 1) ] ]                      // coreInst 2 (BoundImports.[0] = BindCoreFunc (0,0,true))
          compAliasSec [ compAliasCoreExport 0x00uy 2 "inc" ] ]                             // coreFunc 2 (MUST be LCoreFuncBridgeExport (0,0))

    check "w12-alias-bridge-coreinst-match-ok" (
        let consumerMod =
            buildWasm [ funcType [ i32t ] [ i32t ] ] [ impFunc "env" "inc" 0 ] [ 0 ] 0 0
                [ expFunc "run" 1 ] [ codeBody [] (cat [ opLocalGet 0; opCall 0 ]) ] []
        let comp = buildComponent (mkAliasedBridgeBase () @ [
            compCoreInstSec [ compCoreInstFromExports [ ("inc", 0x00uy, 2) ] ]              // coreInst 3
            compCoreModSec consumerMod                                                      // coreMod 2
            compCoreInstSec [ compCoreInstInstantiate 2 [ ("env", 3) ] ]                    // coreInst 4
            compAliasSec [ compAliasCoreExport 0x00uy 4 "run" ]                             // coreFunc 3
            compExportSec [ compExportCoreFunc "run" 3 ]
        ])
        match instantiateComponent (createHost emptyCapabilities) comp 10000 1 with
        | Ok lc ->
            match callComponentExport lc "run" [| 41L |] 5000 with
            | Ok r -> r.ReturnValue = 42L | Err _ -> false
        | Err _ -> false)

    check "w12-alias-bridge-coreinst-mismatch-rejected" (
        let consumerMod =
            buildWasm [ funcType [ i64t ] [ i64t ] ] [ impFunc "env" "inc" 0 ] [ 0 ] 0 0
                [ expFunc "run" 1 ] [ codeBody [] (cat [ opLocalGet 0; opCall 0 ]) ] []
        let comp = buildComponent (mkAliasedBridgeBase () @ [
            compCoreInstSec [ compCoreInstFromExports [ ("inc", 0x00uy, 2) ] ]
            compCoreModSec consumerMod
            compCoreInstSec [ compCoreInstInstantiate 2 [ ("env", 3) ] ]
        ])
        match instantiateComponent (createHost emptyCapabilities) comp 10000 1 with
        | Err Inval -> true | _ -> false)

    check "w12-alias-bridge-multihop-ok" (
        let consumerMod =
            buildWasm [ funcType [ i32t ] [ i32t ] ] [ impFunc "env" "inc" 0 ] [ 0 ] 0 0
                [ expFunc "run" 1 ] [ codeBody [] (cat [ opLocalGet 0; opCall 0 ]) ] []
        let comp = buildComponent (mkAliasedBridgeBase () @ [
            compCoreInstSec [ compCoreInstFromExports [ ("inc", 0x00uy, 2) ] ]              // coreInst 3
            compAliasSec [ compAliasCoreExport 0x00uy 3 "inc" ]                             // coreFunc 3 (LCoreFuncBridgeExport preserved!)
            compCoreInstSec [ compCoreInstFromExports [ ("inc", 0x00uy, 3) ] ]              // coreInst 4
            compCoreModSec consumerMod                                                      // coreMod 2
            compCoreInstSec [ compCoreInstInstantiate 2 [ ("env", 4) ] ]                    // coreInst 5
            compAliasSec [ compAliasCoreExport 0x00uy 5 "run" ]                             // coreFunc 4
            compExportSec [ compExportCoreFunc "run" 4 ]
        ])
        match instantiateComponent (createHost emptyCapabilities) comp 10000 1 with
        | Ok lc ->
            match callComponentExport lc "run" [| 99L |] 5000 with
            | Ok r -> r.ReturnValue = 100L | Err _ -> false
        | Err _ -> false)

    check "w12-alias-bridge-canonlift-match-ok" (
        let comp = buildComponent (mkAliasedBridgeBase () @ [
            compCanonSec [ compCanonLift 2 [] 0 ]                                           // compFunc 1
            compExportSec [ compExport false "inc" 0x01uy 1 ]
        ])
        match instantiateComponent (createHost emptyCapabilities) comp 10000 1 with
        | Ok lc -> callComponentExportTyped lc "inc" [| CValU32 41u |] 5000 = Ok (Some (CValU32 42u))
        | Err _ -> false)

    check "w12-alias-bridge-canonlift-mismatch-rejected" (
        let comp = buildComponent (mkAliasedBridgeBase () @ [
            compCanonSec [ compCanonLift 2 [] 1 ]
            compExportSec [ compExport false "inc" 0x01uy 1 ]
        ])
        match instantiateComponent (createHost emptyCapabilities) comp 10000 1 with
        | Err Inval -> true | _ -> false)

    check "w12-alias-bridge-direct-export-call-ok" (
        let comp = buildComponent (mkAliasedBridgeBase () @ [
            compExportSec [ compExportCoreFunc "inc" 2 ]
        ])
        match instantiateComponent (createHost emptyCapabilities) comp 10000 1 with
        | Ok lc ->
            match callComponentExport lc "inc" [| 10L |] 5000 with
            | Ok r -> r.ReturnValue = 11L | Err _ -> false
        | Err _ -> false)

    // Positive controls confirm raw LCoreFuncExport (index 0) IS accepted in both positions,
    // while aliased LCoreFuncBridgeExport (index 2) IS rejected with Err Inval.
    let mkBridgeReallocTest (reallocCoreFnIdx: int) =
        let reallocSigMod =
            buildWasm [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ] [] [ 0 ] 1 1
                [ expMem "memory" 0; expFunc "r" 0 ] [ codeBody [] (opI32Const 0) ] []
        let reexpMod =
            buildWasm [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ] [ impFunc "env" "r" 0 ] [] 0 0
                [ expFunc "r" 0 ] [] []
        let reallocCompFnTy = cat [
            [| 0x40uy; 0x04uy |]
            wasmName "a"; [| 0x79uy |]
            wasmName "b"; [| 0x79uy |]
            wasmName "c"; [| 0x79uy |]
            wasmName "d"; [| 0x79uy |]
            [| 0x00uy; 0x79uy |] ]
        buildComponent [
            compCoreModSec reallocSigMod                                                    // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]                                // coreInst 0
            compAliasSec [ compAliasCoreExport 0x00uy 0 "r" ]                               // coreFunc 0: LCoreFuncExport
            compTypeSec [ reallocCompFnTy ]                                                 // type 0
            compCanonSec [ compCanonLift 0 [] 0 ]                                           // compFunc 0
            compCanonSec [ compCanonLower 0 [] ]                                            // coreFunc 1
            compCoreInstSec [ compCoreInstFromExports [ ("r", 0x00uy, 1) ] ]                // coreInst 1
            compCoreModSec reexpMod                                                         // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("env", 1) ] ]                    // coreInst 2
            compAliasSec [ compAliasCoreExport 0x00uy 2 "r" ]                               // coreFunc 2: LCoreFuncBridgeExport
            compCanonSec [ compCanonLift 0 [ compCanonOptRealloc reallocCoreFnIdx ] 0 ]
        ]
    check "w12-raw-export-accepted-as-realloc-control" (
        match instantiateComponent (createHost emptyCapabilities) (mkBridgeReallocTest 0) 10000 1 with
        | Ok _ -> true | Err _ -> false)
    check "w12-alias-bridge-rejected-as-realloc" (
        match instantiateComponent (createHost emptyCapabilities) (mkBridgeReallocTest 2) 10000 1 with
        | Err Inval -> true | _ -> false)

    let mkBridgeDtorTest (dtorCoreFnIdx: int) =
        let dtorMod =
            buildWasm [ funcType [ i32t ] [] ] [] [ 0 ] 0 0
                [ expFunc "d" 0 ] [ codeBody [] [||] ] []
        let reexpMod =
            buildWasm [ funcType [ i32t ] [] ] [ impFunc "env" "d" 0 ] [] 0 0
                [ expFunc "d" 0 ] [] []
        buildComponent [
            compCoreModSec dtorMod                                                          // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]                                // coreInst 0
            compAliasSec [ compAliasCoreExport 0x00uy 0 "d" ]                               // coreFunc 0: LCoreFuncExport
            compTypeSec [ u32ToNullFn ]                                                     // type 0: (u32)->()
            compCanonSec [ compCanonLift 0 [] 0 ]                                           // compFunc 0
            compCanonSec [ compCanonLower 0 [] ]                                            // coreFunc 1
            compCoreInstSec [ compCoreInstFromExports [ ("d", 0x00uy, 1) ] ]                // coreInst 1
            compCoreModSec reexpMod                                                         // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("env", 1) ] ]                    // coreInst 2
            compAliasSec [ compAliasCoreExport 0x00uy 2 "d" ]                               // coreFunc 2: LCoreFuncBridgeExport
            compTypeSec [ compTypeResource i32t (Some dtorCoreFnIdx) ]
        ]
    check "w12-raw-export-accepted-as-resource-dtor-control" (
        match instantiateComponent (createHost emptyCapabilities) (mkBridgeDtorTest 0) 10000 1 with
        | Ok _ -> true | Err _ -> false)
    check "w12-alias-bridge-rejected-as-resource-dtor" (
        match instantiateComponent (createHost emptyCapabilities) (mkBridgeDtorTest 2) 10000 1 with
        | Err Inval -> true | _ -> false)

    // --- C. Task 3: Post-lowerCallArgs trampoline rollback on remFuelRef <= 0 and initExecChunkStateWithMode failure ---
    let mkPostLowerFailComp (extraLocals: int) =
        let calleeMemMod = mkBumpReallocMod false
        let calleeCoreMod =
            buildWasm
                [ funcType [ i32t ] [ i32t ]
                  funcType [ i32t ] []
                  funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]
                [ impFunc "r" "rep" 0; impFunc "r" "drop" 1 ]
                [ 2 ] 0 0
                [ expFunc "take" 2 ]
                [ codeBody [ (extraLocals, i32t) ] (cat [
                      opLocalGet 1; opCall 0; opLocalSet 4
                      opLocalGet 1; opCall 1
                      opLocalGet 0; opCall 0; opI32Const 1000; [| 0x6Cuy |]; opLocalGet 4; opI32Add
                  ]) ]
                []
        let calleeChild =
            buildComponent [
                compImportSec [ compImportTypeSubRes "r" ]
                compTypeSec [
                    [| 0x68uy; 0x00uy |]
                    [| 0x69uy; 0x00uy |]
                    cat [ [| 0x40uy; 0x03uy |]
                          wasmName "b"; [| 0x01uy |]
                          wasmName "o"; [| 0x02uy |]
                          wasmName "s"; [| 0x73uy |]
                          [| 0x00uy; 0x79uy |] ]
                ]
                compCanonSec [ compCanonResourceRep 0; compCanonResourceDrop 0 ]
                compCoreInstSec [ compCoreInstFromExports [ ("rep", 0x00uy, 0); ("drop", 0x00uy, 1) ] ]
                compCoreModSec calleeMemMod
                compCoreInstSec [ compCoreInstInstantiate 0 [] ]
                compAliasSec [
                    compAliasCoreExport 0x02uy 1 "memory"
                    compAliasCoreExport 0x00uy 1 "cabi_realloc"
                ]
                compCoreModSec calleeCoreMod
                compCoreInstSec [ compCoreInstInstantiate 1 [ ("r", 0) ] ]
                compAliasSec [ compAliasCoreExport 0x00uy 2 "take" ]
                compCanonSec [ compCanonLift 3 [ compCanonOptMem 0; compCanonOptRealloc 2 ] 3 ]
                compExportSec [ compExport false "take" 0x01uy 0 ]
            ]
        let callerMemMod =
            buildWasm
                [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]
                [] [ 0 ] 1 1
                [ expMem "memory" 0; expFunc "cabi_realloc" 0 ]
                [ codeBody [ (1, i32t) ] (cat [
                      opI32Const 1024; opI32Load 0; opLocalTee 4
                      opI32Const 1024; opLocalGet 4; opLocalGet 3; opI32Add; opI32Const 15; opI32Add; opI32Const -16; [| 0x71uy |]
                      opI32Store 0
                  ]) ]
                [ dataSeg 0 [| byte 'h'; byte 'i' |]
                  dataSeg 1024 [| 0x00uy; 0x08uy; 0x00uy; 0x00uy |] ]
        let callerMod =
            buildWasm
                [ funcType [ i32t ] [ i32t ]
                  funcType [ i32t ] []
                  funcType [ i32t; i32t; i32t; i32t ] [ i32t ]
                  funcType [ i32t; i32t ] [ i32t ] ]
                [ impFunc "r" "new" 0; impFunc "r" "rep" 0; impFunc "r" "drop" 1; impFunc "env" "take" 2 ]
                [ 0; 0; 1; 3 ] 0 0
                [ expFunc "make" 4; expFunc "rep" 5; expFunc "drop" 6; expFunc "call_bridge" 7 ]
                [ codeBody [] (cat [ opLocalGet 0; opCall 0 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 1 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 2 ])
                  codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opI32Const 0; opI32Const 2; opCall 3 ]) ]
                []
        buildComponent [
            compTypeSec [ compTypeResource i32t None ]
            compNestedSec calleeChild
            compInstSec [ compInstInstantiate 0 [ ("r", 0x03uy, None, 0) ] ]
            compAliasSec [ compAliasExport 0x01uy 0 "take" ]
            compCoreModSec callerMemMod
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [
                compAliasCoreExport 0x02uy 0 "memory"
                compAliasCoreExport 0x00uy 0 "cabi_realloc"
            ]
            compCanonSec [
                compCanonLower 0 [ compCanonOptMem 0; compCanonOptRealloc 0 ]
                compCanonResourceNew 0
                compCanonResourceRep 0
                compCanonResourceDrop 0
            ]
            compCoreInstSec [
                compCoreInstFromExports [ ("take", 0x00uy, 1) ]
                compCoreInstFromExports [ ("new", 0x00uy, 2); ("rep", 0x00uy, 3); ("drop", 0x00uy, 4) ]
            ]
            compCoreModSec callerMod
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("env", 1); ("r", 2) ] ]
            compAliasSec [
                compAliasCoreExport 0x00uy 3 "make"
                compAliasCoreExport 0x00uy 3 "rep"
                compAliasCoreExport 0x00uy 3 "drop"
                compAliasCoreExport 0x00uy 3 "call_bridge"
            ]
            compExportSec [
                compExportCoreFunc "make" 5
                compExportCoreFunc "rep" 6
                compExportCoreFunc "drop" 7
                compExportCoreFunc "call_bridge" 8
            ]
        ]

    // Find exact fuel boundary F where call_bridge transitions from Err NoSpc (remFuelRef <= 0 right after lowerCallArgs)
    // to Err Inval (initExecChunkStateWithMode failure right after lowerCallArgs).
    let findExactPostLowerBoundary (compBin: byte[]) : int =
        let host = createHost emptyCapabilities
        match instantiateComponent host compBin 10000 1 with
        | Err _ -> -1
        | Ok lc ->
            match callComponentExport lc "make" [| 1L |] 5000, callComponentExport lc "make" [| 2L |] 5000 with
            | Ok r1, Ok r2 ->
                let h1 = int64 (int r1.ReturnValue)
                let h2 = int64 (int r2.ReturnValue)
                let mutable found = -1
                let mutable f = 1
                while f <= 64 && found < 0 do
                    match callComponentExport lc "call_bridge" [| h1; h2 |] f with
                    | Err Inval -> found <- f - 1
                    | _ -> f <- f + 1
                found
            | _ -> -1

    let postLowerComp = mkPostLowerFailComp maxLocalsPerFunc
    let exactFuel = findExactPostLowerBoundary postLowerComp

    check "w12-trampoline-post-lower-boundary-found" (exactFuel > 0)

    check "w12-trampoline-post-lower-zero-fuel-rollback" (
        let host = createHost emptyCapabilities
        match instantiateComponent host postLowerComp 10000 1 with
        | Err _ -> false
        | Ok lc ->
            match callComponentExport lc "make" [| 111L |] 5000, callComponentExport lc "make" [| 222L |] 5000 with
            | Ok r1, Ok r2 ->
                let h1 = int r1.ReturnValue
                let h2 = int r2.ReturnValue
                let callRes = callComponentExport lc "call_bridge" [| int64 h1; int64 h2 |] exactFuel
                let failOk = callRes = Err NoSpc
                let countIntact = activeGuestResourceCount host = 2
                let h1Live = match callComponentExport lc "rep" [| int64 h1 |] 5000 with Ok r -> r.ReturnValue = 111L | Err _ -> false
                let h2Live = match callComponentExport lc "rep" [| int64 h2 |] 5000 with Ok r -> r.ReturnValue = 222L | Err _ -> false
                let h1Free = guestResourceBorrowCount host h1 = Ok 0
                let h2Free = guestResourceBorrowCount host h2 = Ok 0
                let dropBothOk =
                    (match callComponentExport lc "drop" [| int64 h1 |] 5000 with Ok _ -> true | Err _ -> false)
                    && (match callComponentExport lc "drop" [| int64 h2 |] 5000 with Ok _ -> true | Err _ -> false)
                failOk && countIntact && h1Live && h2Live && h1Free && h2Free && dropBothOk && activeGuestResourceCount host = 0
            | _ -> false)

    check "w12-trampoline-post-lower-init-state-fail-rollback" (
        let host = createHost emptyCapabilities
        match instantiateComponent host postLowerComp 10000 1 with
        | Err _ -> false
        | Ok lc ->
            match callComponentExport lc "make" [| 333L |] 5000, callComponentExport lc "make" [| 444L |] 5000 with
            | Ok r1, Ok r2 ->
                let h1 = int r1.ReturnValue
                let h2 = int r2.ReturnValue
                let callRes = callComponentExport lc "call_bridge" [| int64 h1; int64 h2 |] (exactFuel + 1)
                let failOk = callRes = Err Inval
                let countIntact = activeGuestResourceCount host = 2
                let h1Live = match callComponentExport lc "rep" [| int64 h1 |] 5000 with Ok r -> r.ReturnValue = 333L | Err _ -> false
                let h2Live = match callComponentExport lc "rep" [| int64 h2 |] 5000 with Ok r -> r.ReturnValue = 444L | Err _ -> false
                let h1Free = guestResourceBorrowCount host h1 = Ok 0
                let h2Free = guestResourceBorrowCount host h2 = Ok 0
                let dropBothOk =
                    (match callComponentExport lc "drop" [| int64 h1 |] 5000 with Ok _ -> true | Err _ -> false)
                    && (match callComponentExport lc "drop" [| int64 h2 |] 5000 with Ok _ -> true | Err _ -> false)
                failOk && countIntact && h1Live && h2Live && h1Free && h2Free && dropBothOk && activeGuestResourceCount host = 0
            | _ -> false)

    // Multi-own<R> post-lowerCallArgs rollback on remFuelRef <= 0 and initExecChunkStateWithMode failure
    let mkMultiOwnPostLowerFailComp (extraLocals: int) =
        let calleeMemMod = mkBumpReallocMod false
        let calleeCoreMod =
            buildWasm
                [ funcType [ i32t ] [ i32t ]
                  funcType [ i32t ] []
                  funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]
                [ impFunc "r" "rep" 0; impFunc "r" "drop" 1 ]
                [ 2 ] 0 0
                [ expFunc "take2" 2 ]
                [ codeBody [ (extraLocals, i32t) ] (cat [
                      opLocalGet 0; opCall 0; opI32Const 1000; [| 0x6Cuy |]
                      opLocalGet 1; opCall 0; opI32Add; opLocalSet 4
                      opLocalGet 0; opCall 1
                      opLocalGet 1; opCall 1
                      opLocalGet 4
                  ]) ]
                []
        let calleeChild =
            buildComponent [
                compImportSec [ compImportTypeSubRes "r" ]
                compTypeSec [
                    [| 0x69uy; 0x00uy |]
                    cat [ [| 0x40uy; 0x03uy |]
                          wasmName "a"; [| 0x01uy |]
                          wasmName "b"; [| 0x01uy |]
                          wasmName "s"; [| 0x73uy |]
                          [| 0x00uy; 0x79uy |] ]
                ]
                compCanonSec [ compCanonResourceRep 0; compCanonResourceDrop 0 ]
                compCoreInstSec [ compCoreInstFromExports [ ("rep", 0x00uy, 0); ("drop", 0x00uy, 1) ] ]
                compCoreModSec calleeMemMod
                compCoreInstSec [ compCoreInstInstantiate 0 [] ]
                compAliasSec [
                    compAliasCoreExport 0x02uy 1 "memory"
                    compAliasCoreExport 0x00uy 1 "cabi_realloc"
                ]
                compCoreModSec calleeCoreMod
                compCoreInstSec [ compCoreInstInstantiate 1 [ ("r", 0) ] ]
                compAliasSec [ compAliasCoreExport 0x00uy 2 "take2" ]
                compCanonSec [ compCanonLift 3 [ compCanonOptMem 0; compCanonOptRealloc 2 ] 2 ]
                compExportSec [ compExport false "take2" 0x01uy 0 ]
            ]
        let callerMemMod =
            buildWasm
                [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]
                [] [ 0 ] 1 1
                [ expMem "memory" 0; expFunc "cabi_realloc" 0 ]
                [ codeBody [ (1, i32t) ] (cat [
                      opI32Const 1024; opI32Load 0; opLocalTee 4
                      opI32Const 1024; opLocalGet 4; opLocalGet 3; opI32Add; opI32Const 15; opI32Add; opI32Const -16; [| 0x71uy |]
                      opI32Store 0
                  ]) ]
                [ dataSeg 0 [| byte 'o'; byte 'k' |]
                  dataSeg 1024 [| 0x00uy; 0x08uy; 0x00uy; 0x00uy |] ]
        let callerMod =
            buildWasm
                [ funcType [ i32t ] [ i32t ]
                  funcType [ i32t ] []
                  funcType [ i32t; i32t; i32t; i32t ] [ i32t ]
                  funcType [ i32t; i32t ] [ i32t ] ]
                [ impFunc "r" "new" 0; impFunc "r" "rep" 0; impFunc "r" "drop" 1; impFunc "env" "take2" 2 ]
                [ 0; 0; 1; 3 ] 0 0
                [ expFunc "make" 4; expFunc "rep" 5; expFunc "drop" 6; expFunc "call_bridge" 7 ]
                [ codeBody [] (cat [ opLocalGet 0; opCall 0 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 1 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 2 ])
                  codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opI32Const 0; opI32Const 2; opCall 3 ]) ]
                []
        buildComponent [
            compTypeSec [ compTypeResource i32t None ]
            compNestedSec calleeChild
            compInstSec [ compInstInstantiate 0 [ ("r", 0x03uy, None, 0) ] ]
            compAliasSec [ compAliasExport 0x01uy 0 "take2" ]
            compCoreModSec callerMemMod
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [
                compAliasCoreExport 0x02uy 0 "memory"
                compAliasCoreExport 0x00uy 0 "cabi_realloc"
            ]
            compCanonSec [
                compCanonLower 0 [ compCanonOptMem 0; compCanonOptRealloc 0 ]
                compCanonResourceNew 0
                compCanonResourceRep 0
                compCanonResourceDrop 0
            ]
            compCoreInstSec [
                compCoreInstFromExports [ ("take2", 0x00uy, 1) ]
                compCoreInstFromExports [ ("new", 0x00uy, 2); ("rep", 0x00uy, 3); ("drop", 0x00uy, 4) ]
            ]
            compCoreModSec callerMod
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("env", 1); ("r", 2) ] ]
            compAliasSec [
                compAliasCoreExport 0x00uy 3 "make"
                compAliasCoreExport 0x00uy 3 "rep"
                compAliasCoreExport 0x00uy 3 "drop"
                compAliasCoreExport 0x00uy 3 "call_bridge"
            ]
            compExportSec [
                compExportCoreFunc "make" 5
                compExportCoreFunc "rep" 6
                compExportCoreFunc "drop" 7
                compExportCoreFunc "call_bridge" 8
            ]
        ]

    let multiPostLowerComp = mkMultiOwnPostLowerFailComp maxLocalsPerFunc
    let multiExactFuel = findExactPostLowerBoundary multiPostLowerComp

    check "w12-trampoline-multi-own-post-lower-zero-fuel-rollback" (
        multiExactFuel > 0 && (
        let host = createHost emptyCapabilities
        match instantiateComponent host multiPostLowerComp 10000 1 with
        | Err _ -> false
        | Ok lc ->
            match callComponentExport lc "make" [| 55L |] 5000, callComponentExport lc "make" [| 66L |] 5000 with
            | Ok r1, Ok r2 ->
                let h1 = int r1.ReturnValue
                let h2 = int r2.ReturnValue
                let callRes = callComponentExport lc "call_bridge" [| int64 h1; int64 h2 |] multiExactFuel
                let failOk = callRes = Err NoSpc
                let countIntact = activeGuestResourceCount host = 2
                let h1Live = match callComponentExport lc "rep" [| int64 h1 |] 5000 with Ok r -> r.ReturnValue = 55L | Err _ -> false
                let h2Live = match callComponentExport lc "rep" [| int64 h2 |] 5000 with Ok r -> r.ReturnValue = 66L | Err _ -> false
                let dropOk =
                    (match callComponentExport lc "drop" [| int64 h1 |] 5000 with Ok _ -> true | Err _ -> false)
                    && (match callComponentExport lc "drop" [| int64 h2 |] 5000 with Ok _ -> true | Err _ -> false)
                failOk && countIntact && h1Live && h2Live && dropOk && activeGuestResourceCount host = 0
            | _ -> false))

    check "w12-trampoline-multi-own-post-lower-init-state-fail-rollback" (
        multiExactFuel > 0 && (
        let host = createHost emptyCapabilities
        match instantiateComponent host multiPostLowerComp 10000 1 with
        | Err _ -> false
        | Ok lc ->
            match callComponentExport lc "make" [| 77L |] 5000, callComponentExport lc "make" [| 88L |] 5000 with
            | Ok r1, Ok r2 ->
                let h1 = int r1.ReturnValue
                let h2 = int r2.ReturnValue
                let callRes = callComponentExport lc "call_bridge" [| int64 h1; int64 h2 |] (multiExactFuel + 1)
                let failOk = callRes = Err Inval
                let countIntact = activeGuestResourceCount host = 2
                let h1Live = match callComponentExport lc "rep" [| int64 h1 |] 5000 with Ok r -> r.ReturnValue = 77L | Err _ -> false
                let h2Live = match callComponentExport lc "rep" [| int64 h2 |] 5000 with Ok r -> r.ReturnValue = 88L | Err _ -> false
                let dropOk =
                    (match callComponentExport lc "drop" [| int64 h1 |] 5000 with Ok _ -> true | Err _ -> false)
                    && (match callComponentExport lc "drop" [| int64 h2 |] 5000 with Ok _ -> true | Err _ -> false)
                failOk && countIntact && h1Live && h2Live && dropOk && activeGuestResourceCount host = 0
            | _ -> false))

// ============================================================================
// 28. Wave 13: direct/re-export BindHost sig validation & typed root-entry rollback
// ============================================================================

let testWave13 () =
    let compExportCoreFunc (name: string) (idx: int) : byte[] =
        cat [ [| 0x00uy |]; wasmName name; [| 0x00uy; 0x00uy |]; lebU32 (uint32 idx); [| 0x00uy |] ]

    let rngCaps = { emptyCapabilities with Rng = Some (deterministicRng 0x3333UL) }

    // --- A. Direct unaliased host import binding (argInstIdx < 0) ---
    let mkDirectHostImport (modName: string) (fieldName: string) (pTypes: byte list) (rTypes: byte list) =
        let m =
            buildWasm [ funcType pTypes rTypes ] [ impFunc modName fieldName 0 ] [ 0 ] 0 0
                [ expFunc "run" 1 ]
                [ codeBody [] (
                    let pushArgs = pTypes |> List.map (fun t -> if t = i64t then [| 0x42uy; 0x00uy |] else opI32Const 0) |> cat
                    cat [ pushArgs; opCall 0 ]) ]
                []
        buildComponent [
            compCoreModSec m                                    // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]    // coreInst 0 (argInstIdx < 0)
            compAliasSec [ compAliasCoreExport 0x00uy 0 "run" ] // coreFunc 0
            compExportSec [ compExportCoreFunc "run" 0 ]
        ]

    check "w13-direct-host-match-ok" (
        match instantiateComponent (createHost rngCaps) (mkDirectHostImport "wasi:random/random" "get-random-u64" [] [ i64t ]) 10000 1 with
        | Ok lc ->
            match callComponentExport lc "run" [||] 5000 with
            | Ok _ -> true | Err _ -> false
        | Err _ -> false)
    check "w13-direct-host-versioned-match-ok" (
        match instantiateComponent (createHost rngCaps) (mkDirectHostImport "wasi:random/random@0.2.0" "get-random-u64" [] [ i64t ]) 10000 1 with
        | Ok lc ->
            match callComponentExport lc "run" [||] 5000 with
            | Ok _ -> true | Err _ -> false
        | Err _ -> false)
    check "w13-direct-host-result-mismatch-rejected" (
        match instantiateComponent (createHost rngCaps) (mkDirectHostImport "wasi:random/random" "get-random-u64" [] [ i32t ]) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w13-direct-host-param-mismatch-rejected" (
        match instantiateComponent (createHost rngCaps) (mkDirectHostImport "wasi:random/random" "get-random-u64" [ i32t ] [ i64t ]) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w13-direct-host-versioned-mismatch-rejected" (
        match instantiateComponent (createHost rngCaps) (mkDirectHostImport "wasi:random/random@0.2.0" "get-random-u64" [] [ i32t ]) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w13-direct-host-ungranted-rejected" (
        match instantiateComponent (createHost emptyCapabilities) (mkDirectHostImport "wasi:random/random" "get-random-u64" [] [ i32t ]) 10000 1 with
        | Err NoSys -> true | _ -> false)
    check "w13-direct-host-p1-match-ok" (
        let m =
            buildWasm [ funcType [ i32t; i32t ] [ i32t ]; funcType [] [ i32t ] ]
                [ impFunc "wasi_snapshot_preview1" "random_get" 0 ]
                [ 1 ] 1 1
                [ expFunc "run" 1 ]
                [ codeBody [] (cat [ opI32Const 0; opI32Const 8; opCall 0 ]) ]
                []
        let comp = buildComponent [
            compCoreModSec m
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [ compAliasCoreExport 0x00uy 0 "run" ]
            compExportSec [ compExportCoreFunc "run" 0 ]
        ]
        match instantiateComponent (createHost rngCaps) comp 10000 1 with
        | Ok lc ->
            match callComponentExport lc "run" [||] 5000 with
            | Ok r -> r.ReturnValue = 0L | Err _ -> false
        | Err _ -> false)
    check "w13-direct-host-p1-mismatch-rejected" (
        match instantiateComponent (createHost rngCaps) (mkDirectHostImport "wasi_snapshot_preview1" "random_get" [ i32t ] [ i32t ]) 10000 1 with
        | Err Inval -> true | _ -> false)

    // --- B. LCoreInstModule direct BindHost re-export ---
    let mkDirectModBindHostReexp (reexpParams: byte list) (reexpResults: byte list) (consumerParams: byte list) (consumerResults: byte list) =
        let reexpMod =
            buildWasm [ funcType reexpParams reexpResults ]
                [ impFunc "wasi:random/random" "get-random-u64" 0 ] [] 0 0
                [ expFunc "rng" 0 ] [] []
        let consumerMod =
            buildWasm [ funcType consumerParams consumerResults ]
                [ impFunc "env" "rng" 0 ] [ 0 ] 0 0
                [ expFunc "run" 1 ]
                [ codeBody [] (if consumerResults.Length > 0 then opCall 0 else cat [ opCall 0; [| 0x1Auy |] ]) ]
                []
        buildComponent [
            compCoreModSec reexpMod                                             // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]                    // coreInst 0 (LCoreInstModule, BoundImports.[0] = BindHost)
            compCoreModSec consumerMod                                          // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("env", 0) ] ]        // coreInst 1 (direct LCoreInstModule re-export!)
            compAliasSec [ compAliasCoreExport 0x00uy 1 "run" ]                 // coreFunc 0
            compExportSec [ compExportCoreFunc "run" 0 ]
        ]

    check "w13-mod-bindhost-reexp-match-ok" (
        match instantiateComponent (createHost rngCaps) (mkDirectModBindHostReexp [] [ i64t ] [] [ i64t ]) 10000 1 with
        | Ok lc ->
            match callComponentExport lc "run" [||] 5000 with
            | Ok _ -> true | Err _ -> false
        | Err _ -> false)
    check "w13-mod-bindhost-reexp-consumer-mismatch-rejected" (
        match instantiateComponent (createHost rngCaps) (mkDirectModBindHostReexp [] [ i64t ] [] [ i32t ]) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w13-mod-bindhost-reexp-provider-mismatch-rejected" (
        match instantiateComponent (createHost rngCaps) (mkDirectModBindHostReexp [] [ i32t ] [] [ i32t ]) 10000 1 with
        | Err Inval -> true | _ -> false)
    check "w13-mod-bindhost-reexp-ungranted-rejected" (
        match instantiateComponent (createHost emptyCapabilities) (mkDirectModBindHostReexp [] [ i64t ] [] [ i64t ]) 10000 1 with
        | Err NoSys -> true | _ -> false)

    // --- C. execLinkedCompFuncTyped post-lowerCallArgs rollback (root-entry typed calls) ---
    let mkBumpReallocMod () =
        buildWasm
            [ funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]
            [] [ 0 ] 1 1
            [ expMem "memory" 0; expFunc "cabi_realloc" 0 ]
            [ codeBody [ (1, i32t) ] (cat [
                  opI32Const 1024; opI32Load 0; opLocalTee 4
                  opI32Const 1024; opLocalGet 4; opLocalGet 3; opI32Add; opI32Const 15; opI32Add; opI32Const -16; [| 0x71uy |]
                  opI32Store 0
              ]) ]
            [ dataSeg 1024 [| 0x00uy; 0x08uy; 0x00uy; 0x00uy |] ]

    let mkRootTypedPostLowerFailComp (extraLocals: int) =
        let memMod = mkBumpReallocMod ()
        let coreMod =
            buildWasm
                [ funcType [ i32t ] [ i32t ]
                  funcType [ i32t ] []
                  funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]
                [ impFunc "r" "new" 0; impFunc "r" "rep" 0; impFunc "r" "drop" 1 ]
                [ 0; 0; 1; 2 ] 0 0
                [ expFunc "make" 3; expFunc "rep" 4; expFunc "drop" 5; expFunc "take" 6 ]
                [ codeBody [] (cat [ opLocalGet 0; opCall 0 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 1 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 2 ])
                  codeBody [ (extraLocals, i32t) ] (cat [
                      opLocalGet 1; opCall 1; opLocalSet 4
                      opLocalGet 1; opCall 2
                      opLocalGet 0; opCall 1; opI32Const 1000; [| 0x6Cuy |]; opLocalGet 4; opI32Add
                  ]) ]
                []
        buildComponent [
            compTypeSec [
                compTypeResource i32t None                                          // type 0: resource r
                [| 0x69uy; 0x00uy |]                                                // type 1: own<r>
                [| 0x68uy; 0x00uy |]                                                // type 2: borrow<r>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "v"; [| 0x79uy; 0x00uy; 0x01uy |] ] // type 3: (v: u32) -> own<r>
                cat [ [| 0x40uy; 0x01uy |]; wasmName "h"; [| 0x02uy; 0x00uy; 0x79uy |] ] // type 4: (h: borrow<r>) -> u32
                cat [ [| 0x40uy; 0x01uy |]; wasmName "h"; [| 0x01uy; 0x01uy; 0x00uy |] ] // type 5: (h: own<r>) -> ()
                cat [ [| 0x40uy; 0x03uy |]
                      wasmName "b"; [| 0x02uy |]
                      wasmName "o"; [| 0x01uy |]
                      wasmName "s"; [| 0x73uy |]
                      [| 0x00uy; 0x79uy |] ]                                         // type 6: (b: borrow<r>, o: own<r>, s: string) -> u32
            ]
            compCanonSec [
                compCanonResourceNew 0                                              // coreFunc 0
                compCanonResourceRep 0                                              // coreFunc 1
                compCanonResourceDrop 0                                             // coreFunc 2
            ]
            compCoreInstSec [ compCoreInstFromExports [ ("new", 0x00uy, 0); ("rep", 0x00uy, 1); ("drop", 0x00uy, 2) ] ] // coreInst 0
            compCoreModSec memMod                                                   // coreMod 0
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]                        // coreInst 1
            compAliasSec [
                compAliasCoreExport 0x02uy 1 "memory"                               // coreMem 0
                compAliasCoreExport 0x00uy 1 "cabi_realloc"                         // coreFunc 3
            ]
            compCoreModSec coreMod                                                  // coreMod 1
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("r", 0) ] ]              // coreInst 2
            compAliasSec [
                compAliasCoreExport 0x00uy 2 "make"                                 // coreFunc 4
                compAliasCoreExport 0x00uy 2 "rep"                                  // coreFunc 5
                compAliasCoreExport 0x00uy 2 "drop"                                 // coreFunc 6
                compAliasCoreExport 0x00uy 2 "take"                                 // coreFunc 7
            ]
            compCanonSec [
                compCanonLift 4 [] 3                                                // compFunc 0: make
                compCanonLift 5 [] 4                                                // compFunc 1: rep
                compCanonLift 6 [] 5                                                // compFunc 2: drop
                compCanonLift 7 [ compCanonOptMem 0; compCanonOptRealloc 3 ] 6      // compFunc 3: take
            ]
            compExportSec [
                compExport false "make" 0x01uy 0
                compExport false "rep" 0x01uy 1
                compExport false "drop" 0x01uy 2
                compExport false "take" 0x01uy 3
            ]
        ]

    let findExactTypedPostLowerBoundary (compBin: byte[]) (mkArgs: int -> int -> CabiVal[]) : int =
        let host = createHost emptyCapabilities
        match instantiateComponent host compBin 10000 1 with
        | Err _ -> -1
        | Ok lc ->
            match callComponentExportTyped lc "make" [| CValU32 1u |] 5000, callComponentExportTyped lc "make" [| CValU32 2u |] 5000 with
            | Ok (Some (CValOwn h1)), Ok (Some (CValOwn h2)) ->
                let mutable found = -1
                let mutable f = 1
                while f <= 64 && found < 0 do
                    match callComponentExportTyped lc "take" (mkArgs h1 h2) f with
                    | Err Inval -> found <- f - 1
                    | _ -> f <- f + 1
                found
            | _ -> -1

    let singleArgs h1 h2 = [| CValBorrow h1; CValOwn h2; CValString "hi" |]
    let rootValidComp = mkRootTypedPostLowerFailComp 1
    let rootFailComp = mkRootTypedPostLowerFailComp maxLocalsPerFunc
    let rootExactFuel = findExactTypedPostLowerBoundary rootFailComp singleArgs

    check "w13-typed-post-lower-sanity-ok" (
        let host = createHost emptyCapabilities
        match instantiateComponent host rootValidComp 10000 1 with
        | Err _ -> false
        | Ok lc ->
            match callComponentExportTyped lc "make" [| CValU32 12u |] 5000, callComponentExportTyped lc "make" [| CValU32 34u |] 5000 with
            | Ok (Some (CValOwn h1)), Ok (Some (CValOwn h2)) ->
                callComponentExportTyped lc "take" (singleArgs h1 h2) 5000 = Ok (Some (CValU32 12034u))
                && activeGuestResourceCount host = 1
                && callComponentExportTyped lc "drop" [| CValOwn h1 |] 5000 = Ok None
                && activeGuestResourceCount host = 0
            | _ -> false)

    check "w13-typed-post-lower-boundary-found" (rootExactFuel > 0)

    check "w13-typed-post-lower-zero-fuel-rollback" (
        rootExactFuel > 0 && (
        let host = createHost emptyCapabilities
        match instantiateComponent host rootFailComp 10000 1 with
        | Err _ -> false
        | Ok lc ->
            match callComponentExportTyped lc "make" [| CValU32 111u |] 5000, callComponentExportTyped lc "make" [| CValU32 222u |] 5000 with
            | Ok (Some (CValOwn h1)), Ok (Some (CValOwn h2)) ->
                let callRes = callComponentExportTyped lc "take" (singleArgs h1 h2) rootExactFuel
                let failOk = callRes = Err NoSpc
                let countIntact = activeGuestResourceCount host = 2 && activeOwnedResourceCount host 0 = 2
                let h1Live = callComponentExportTyped lc "rep" [| CValBorrow h1 |] 5000 = Ok (Some (CValU32 111u))
                let h2Live = callComponentExportTyped lc "rep" [| CValBorrow h2 |] 5000 = Ok (Some (CValU32 222u))
                let h1Free = guestResourceBorrowCount host h1 = Ok 0
                let h2Free = guestResourceBorrowCount host h2 = Ok 0
                let dropBothOk =
                    callComponentExportTyped lc "drop" [| CValOwn h1 |] 5000 = Ok None
                    && callComponentExportTyped lc "drop" [| CValOwn h2 |] 5000 = Ok None
                failOk && countIntact && h1Live && h2Live && h1Free && h2Free && dropBothOk && activeGuestResourceCount host = 0
            | _ -> false))

    check "w13-typed-post-lower-init-state-fail-rollback" (
        rootExactFuel > 0 && (
        let host = createHost emptyCapabilities
        match instantiateComponent host rootFailComp 10000 1 with
        | Err _ -> false
        | Ok lc ->
            match callComponentExportTyped lc "make" [| CValU32 333u |] 5000, callComponentExportTyped lc "make" [| CValU32 444u |] 5000 with
            | Ok (Some (CValOwn h1)), Ok (Some (CValOwn h2)) ->
                let callRes = callComponentExportTyped lc "take" (singleArgs h1 h2) (rootExactFuel + 1)
                let failOk = callRes = Err Inval
                let countIntact = activeGuestResourceCount host = 2 && activeOwnedResourceCount host 0 = 2
                let h1Live = callComponentExportTyped lc "rep" [| CValBorrow h1 |] 5000 = Ok (Some (CValU32 333u))
                let h2Live = callComponentExportTyped lc "rep" [| CValBorrow h2 |] 5000 = Ok (Some (CValU32 444u))
                let h1Free = guestResourceBorrowCount host h1 = Ok 0
                let h2Free = guestResourceBorrowCount host h2 = Ok 0
                let dropBothOk =
                    callComponentExportTyped lc "drop" [| CValOwn h1 |] 5000 = Ok None
                    && callComponentExportTyped lc "drop" [| CValOwn h2 |] 5000 = Ok None
                failOk && countIntact && h1Live && h2Live && h1Free && h2Free && dropBothOk && activeGuestResourceCount host = 0
            | _ -> false))

    let mkRootTypedMultiOwnPostLowerFailComp (extraLocals: int) =
        let memMod = mkBumpReallocMod ()
        let coreMod =
            buildWasm
                [ funcType [ i32t ] [ i32t ]
                  funcType [ i32t ] []
                  funcType [ i32t; i32t; i32t; i32t ] [ i32t ] ]
                [ impFunc "r" "new" 0; impFunc "r" "rep" 0; impFunc "r" "drop" 1 ]
                [ 0; 0; 1; 2 ] 0 0
                [ expFunc "make" 3; expFunc "rep" 4; expFunc "drop" 5; expFunc "take" 6 ]
                [ codeBody [] (cat [ opLocalGet 0; opCall 0 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 1 ])
                  codeBody [] (cat [ opLocalGet 0; opCall 2 ])
                  codeBody [ (extraLocals, i32t) ] (cat [
                      opLocalGet 0; opCall 1; opI32Const 1000; [| 0x6Cuy |]
                      opLocalGet 1; opCall 1; opI32Add; opLocalSet 4
                      opLocalGet 0; opCall 2
                      opLocalGet 1; opCall 2
                      opLocalGet 4
                  ]) ]
                []
        buildComponent [
            compTypeSec [
                compTypeResource i32t None
                [| 0x69uy; 0x00uy |]
                [| 0x68uy; 0x00uy |]
                cat [ [| 0x40uy; 0x01uy |]; wasmName "v"; [| 0x79uy; 0x00uy; 0x01uy |] ]
                cat [ [| 0x40uy; 0x01uy |]; wasmName "h"; [| 0x02uy; 0x00uy; 0x79uy |] ]
                cat [ [| 0x40uy; 0x01uy |]; wasmName "h"; [| 0x01uy; 0x01uy; 0x00uy |] ]
                cat [ [| 0x40uy; 0x03uy |]
                      wasmName "a"; [| 0x01uy |]
                      wasmName "b"; [| 0x01uy |]
                      wasmName "s"; [| 0x73uy |]
                      [| 0x00uy; 0x79uy |] ]
            ]
            compCanonSec [ compCanonResourceNew 0; compCanonResourceRep 0; compCanonResourceDrop 0 ]
            compCoreInstSec [ compCoreInstFromExports [ ("new", 0x00uy, 0); ("rep", 0x00uy, 1); ("drop", 0x00uy, 2) ] ]
            compCoreModSec memMod
            compCoreInstSec [ compCoreInstInstantiate 0 [] ]
            compAliasSec [
                compAliasCoreExport 0x02uy 1 "memory"
                compAliasCoreExport 0x00uy 1 "cabi_realloc"
            ]
            compCoreModSec coreMod
            compCoreInstSec [ compCoreInstInstantiate 1 [ ("r", 0) ] ]
            compAliasSec [
                compAliasCoreExport 0x00uy 2 "make"
                compAliasCoreExport 0x00uy 2 "rep"
                compAliasCoreExport 0x00uy 2 "drop"
                compAliasCoreExport 0x00uy 2 "take"
            ]
            compCanonSec [
                compCanonLift 4 [] 3
                compCanonLift 5 [] 4
                compCanonLift 6 [] 5
                compCanonLift 7 [ compCanonOptMem 0; compCanonOptRealloc 3 ] 6
            ]
            compExportSec [
                compExport false "make" 0x01uy 0
                compExport false "rep" 0x01uy 1
                compExport false "drop" 0x01uy 2
                compExport false "take" 0x01uy 3
            ]
        ]

    let multiArgs h1 h2 = [| CValOwn h1; CValOwn h2; CValString "ok" |]
    let multiRootFailComp = mkRootTypedMultiOwnPostLowerFailComp maxLocalsPerFunc
    let multiRootExactFuel = findExactTypedPostLowerBoundary multiRootFailComp multiArgs

    check "w13-typed-multi-own-post-lower-zero-fuel-rollback" (
        multiRootExactFuel > 0 && (
        let host = createHost emptyCapabilities
        match instantiateComponent host multiRootFailComp 10000 1 with
        | Err _ -> false
        | Ok lc ->
            match callComponentExportTyped lc "make" [| CValU32 55u |] 5000, callComponentExportTyped lc "make" [| CValU32 66u |] 5000 with
            | Ok (Some (CValOwn h1)), Ok (Some (CValOwn h2)) ->
                let callRes = callComponentExportTyped lc "take" (multiArgs h1 h2) multiRootExactFuel
                let failOk = callRes = Err NoSpc
                let countIntact = activeGuestResourceCount host = 2 && activeOwnedResourceCount host 0 = 2
                let h1Live = callComponentExportTyped lc "rep" [| CValBorrow h1 |] 5000 = Ok (Some (CValU32 55u))
                let h2Live = callComponentExportTyped lc "rep" [| CValBorrow h2 |] 5000 = Ok (Some (CValU32 66u))
                let dropOk =
                    callComponentExportTyped lc "drop" [| CValOwn h1 |] 5000 = Ok None
                    && callComponentExportTyped lc "drop" [| CValOwn h2 |] 5000 = Ok None
                failOk && countIntact && h1Live && h2Live && dropOk && activeGuestResourceCount host = 0
            | _ -> false))

    check "w13-typed-multi-own-post-lower-init-state-fail-rollback" (
        multiRootExactFuel > 0 && (
        let host = createHost emptyCapabilities
        match instantiateComponent host multiRootFailComp 10000 1 with
        | Err _ -> false
        | Ok lc ->
            match callComponentExportTyped lc "make" [| CValU32 77u |] 5000, callComponentExportTyped lc "make" [| CValU32 88u |] 5000 with
            | Ok (Some (CValOwn h1)), Ok (Some (CValOwn h2)) ->
                let callRes = callComponentExportTyped lc "take" (multiArgs h1 h2) (multiRootExactFuel + 1)
                let failOk = callRes = Err Inval
                let countIntact = activeGuestResourceCount host = 2 && activeOwnedResourceCount host 0 = 2
                let h1Live = callComponentExportTyped lc "rep" [| CValBorrow h1 |] 5000 = Ok (Some (CValU32 77u))
                let h2Live = callComponentExportTyped lc "rep" [| CValBorrow h2 |] 5000 = Ok (Some (CValU32 88u))
                let dropOk =
                    callComponentExportTyped lc "drop" [| CValOwn h1 |] 5000 = Ok None
                    && callComponentExportTyped lc "drop" [| CValOwn h2 |] 5000 = Ok None
                failOk && countIntact && h1Live && h2Live && dropOk && activeGuestResourceCount host = 0
            | _ -> false))

// ============================================================================
// 29. Wave 14: instantiateModule host import signature validation
// ============================================================================

let testWave14 () =
    let mkImpMod (imports: (string * string * byte list * byte list) list) =
        let types = imports |> List.map (fun (_, _, ps, rs) -> funcType ps rs)
        let voidIdx = types.Length
        let imps = imports |> List.mapi (fun i (m, f, _, _) -> impFunc m f i)
        buildWasm
            (types @ [ funcType [] [] ])
            imps
            [ voidIdx ] 1 1
            [ expFunc "main" imports.Length ]
            [ codeBody [] [||] ]
            []

    let isOk r = match r with Ok _ -> true | Err _ -> false
    let hEmpty = createHost emptyCapabilities
    let hFull =
        createHost {
            emptyCapabilities with
                Stdout = Some (createCaptureSink 64)
                Stderr = Some (createCaptureSink 64)
                Clock = Some (makeTestClock ())
                Rng = Some (deterministicRng 0x1414UL)
                Fs = Some (createMemFsCap FsReadWrite 128L 4 [||])
                Net = Some (createNetCap [| { Host = "a.local"; Port = 443 } |] 1 64L 64L (createMockTcpOps true))
                Fonts = Some (createMemFontsCap [||] None None false)
                Kv = Some (createKvCap KvReadWrite 4 64L [||])
        }

    // 1. Exact signature matches (unversioned, versioned @0.2.0, Preview 1, io/streams)
    check "w14-inst-match-p1-all" (
        instantiateModule hFull (mkImpMod [
            ("wasi_snapshot_preview1", "fd_write", [ i32t; i32t; i32t; i32t ], [ i32t ])
            ("wasi_snapshot_preview1", "clock_time_get", [ i32t; i64t; i32t ], [ i32t ])
            ("wasi_snapshot_preview1", "random_get", [ i32t; i32t ], [ i32t ])
            ("wasi_snapshot_preview1", "proc_exit", [ i32t ], [])
        ]) 1 |> isOk)

    check "w14-inst-match-versioned-stdout" (
        instantiateModule hFull (mkImpMod [
            ("wasi:cli/stdout@0.2.0", "write", [ i32t; i32t ], [ i32t ])
        ]) 1 |> isOk)

    check "w14-inst-match-versioned-rng" (
        instantiateModule hFull (mkImpMod [
            ("wasi:random/random@0.2.0", "get-random-bytes", [ i32t; i32t ], [ i32t ])
        ]) 1 |> isOk)

    check "w14-inst-match-versioned-clock" (
        instantiateModule hFull (mkImpMod [
            ("wasi:clocks/monotonic-clock@0.2.0", "now", [], [ i64t ])
        ]) 1 |> isOk)

    check "w14-inst-match-fs-tcp-caps" (
        instantiateModule hFull (mkImpMod [
            ("wasi:filesystem/types", "read", [ i64t; i32t; i32t ], [ i32t ])
            ("wasi:filesystem/types", "close", [ i64t ], [ i32t ])
            ("wasi:sockets/tcp", "send", [ i64t; i32t; i32t ], [ i32t ])
            ("wasi:sockets/tcp", "close", [ i64t ], [ i32t ])
            ("rbt:cap/fonts", "list", [ i32t; i32t ], [ i32t ])
            ("rbt:cap/kv", "set", [ i32t; i32t; i32t; i32t ], [ i32t ])
        ]) 1 |> isOk)

    // 2. Param & result mismatches on granted imports -> Err Inval
    check "w14-inst-param-type-mismatch" (
        match instantiateModule hFull (mkImpMod [
            ("wasi_snapshot_preview1", "random_get", [ i64t; i32t ], [ i32t ])
        ]) 1 with Err Inval -> true | _ -> false)

    check "w14-inst-param-count-mismatch" (
        match instantiateModule hFull (mkImpMod [
            ("wasi:cli/stdout", "write", [ i32t ], [ i32t ])
        ]) 1 with Err Inval -> true | _ -> false)

    check "w14-inst-result-type-mismatch" (
        match instantiateModule hFull (mkImpMod [
            ("wasi:cli/stdout", "write", [ i32t; i32t ], [ i64t ])
        ]) 1 with Err Inval -> true | _ -> false)

    check "w14-inst-result-count-extra" (
        match instantiateModule hFull (mkImpMod [
            ("wasi_snapshot_preview1", "proc_exit", [ i32t ], [ i32t ])
        ]) 1 with Err Inval -> true | _ -> false)

    check "w14-inst-result-count-missing" (
        match instantiateModule hFull (mkImpMod [
            ("wasi:cli/stdout", "write", [ i32t; i32t ], [])
        ]) 1 with Err Inval -> true | _ -> false)

    check "w14-inst-fs-close-i64-mismatch" (
        match instantiateModule hFull (mkImpMod [
            ("wasi:filesystem/types", "close", [ i64t ], [ i64t ])
        ]) 1 with Err Inval -> true | _ -> false)

    check "w14-inst-tcp-close-i64-mismatch" (
        match instantiateModule hFull (mkImpMod [
            ("wasi:sockets/tcp", "close", [ i64t ], [ i64t ])
        ]) 1 with Err Inval -> true | _ -> false)

    check "w14-inst-kv-set-i64-mismatch" (
        match instantiateModule hFull (mkImpMod [
            ("rbt:cap/kv", "set", [ i32t; i32t; i32t; i32t ], [ i64t ])
        ]) 1 with Err Inval -> true | _ -> false)

    // 3. Versioned interface mismatches -> Err Inval
    check "w14-inst-ver-stdout-result-mismatch" (
        match instantiateModule hFull (mkImpMod [
            ("wasi:cli/stdout@0.2.0", "write", [ i32t; i32t ], [ i64t ])
        ]) 1 with Err Inval -> true | _ -> false)

    check "w14-inst-ver-rng-param-mismatch" (
        match instantiateModule hFull (mkImpMod [
            ("wasi:random/random@0.2.0", "get-random-bytes", [ i32t; i64t ], [ i32t ])
        ]) 1 with Err Inval -> true | _ -> false)

    check "w14-inst-ver-clock-result-mismatch" (
        match instantiateModule hFull (mkImpMod [
            ("wasi:clocks/monotonic-clock@0.2.0", "now", [], [ i32t ])
        ]) 1 with Err Inval -> true | _ -> false)

    check "w14-inst-ver-streams-result-mismatch" (
        match instantiateModule hFull (mkImpMod [
            ("wasi:io/streams@0.2.0", "write", [ i64t; i32t; i32t ], [ i64t ])
        ]) 1 with Err Inval -> true | _ -> false)

    // 4. Ungranted-before-sig-check precedence -> Err NoSys
    check "w14-inst-ungranted-stdout-badsig-nosys" (
        match instantiateModule hEmpty (mkImpMod [
            ("wasi:cli/stdout", "write", [ i32t; i32t ], [ i64t ])
        ]) 1 with Err NoSys -> true | _ -> false)

    check "w14-inst-ungranted-ver-rng-badsig-nosys" (
        match instantiateModule hEmpty (mkImpMod [
            ("wasi:random/random@0.2.0", "get-random-bytes", [ i64t ], [])
        ]) 1 with Err NoSys -> true | _ -> false)

    check "w14-inst-ungranted-p1-clock-badsig-nosys" (
        match instantiateModule hEmpty (mkImpMod [
            ("wasi_snapshot_preview1", "clock_time_get", [ i32t ], [])
        ]) 1 with Err NoSys -> true | _ -> false)

    check "w14-inst-ungranted-p1-rng-badsig-nosys" (
        match instantiateModule hEmpty (mkImpMod [
            ("wasi_snapshot_preview1", "random_get", [ i32t; i32t ], [ i64t ])
        ]) 1 with Err NoSys -> true | _ -> false)

    check "w14-inst-unknown-mod-nosys" (
        match instantiateModule hFull (mkImpMod [
            ("env", "bogus", [], [])
        ]) 1 with Err NoSys -> true | _ -> false)

    check "w14-inst-unknown-field-nosys" (
        match instantiateModule hFull (mkImpMod [
            ("wasi:cli/stdout", "nope", [ i32t; i32t ], [ i32t ])
        ]) 1 with Err NoSys -> true | _ -> false)

    // Multi-import ordering (stops at first failing import, matching W13 CoreInstInstantiate)
    check "w14-inst-multi-ungranted-before-mismatch" (
        match instantiateModule hEmpty (mkImpMod [
            ("wasi:cli/stdout", "write", [ i32t; i32t ], [ i64t ])
            ("wasi_snapshot_preview1", "fd_write", [ i32t ], [])
        ]) 1 with Err NoSys -> true | _ -> false)

    check "w14-inst-multi-mismatch-then-ok" (
        match instantiateModule hFull (mkImpMod [
            ("wasi:cli/stdout", "write", [ i32t; i32t ], [ i64t ])
            ("wasi:cli/stderr", "write", [ i32t; i32t ], [ i32t ])
        ]) 1 with Err Inval -> true | _ -> false)

    check "w14-inst-multi-ok-then-mismatch" (
        match instantiateModule hFull (mkImpMod [
            ("wasi:cli/stdout", "write", [ i32t; i32t ], [ i32t ])
            ("wasi:cli/stderr", "write", [ i32t; i32t ], [ i64t ])
        ]) 1 with Err Inval -> true | _ -> false)

    check "w14-inst-multi-mismatch-then-ungranted" (
        let hStdoutOnly = createHost { emptyCapabilities with Stdout = Some (createCaptureSink 16) }
        match instantiateModule hStdoutOnly (mkImpMod [
            ("wasi:cli/stdout", "write", [ i32t; i32t ], [ i64t ])
            ("wasi:cli/stderr", "write", [ i32t; i32t ], [ i32t ])
        ]) 1 with Err Inval -> true | _ -> false)

    // 5. Reject happens before any guest code executes
    check "w14-inst-no-exec-on-mismatch" (
        let hExec = createHost { emptyCapabilities with Stdout = Some (createCaptureSink 16); Stderr = Some (createCaptureSink 16) }
        let wasm =
            buildWasm
                [ funcType [ i32t; i32t ] [ i32t ]
                  funcType [ i32t; i32t ] [ i64t ]
                  funcType [] [] ]
                [ impFunc "wasi:cli/stdout" "write" 0
                  impFunc "wasi:cli/stderr" "write" 1 ]
                [ 2 ] 1 1
                [ expFunc "main" 2 ]
                [ codeBody [] (cat [ opI32Const 0; opI32Const 4; opCall 0; opDrop ]) ]
                [ dataSeg 0 (encUtf8 "boom") ]
        let r = runModule hExec wasm "main" [||] 1000 1
        (match r with Err Inval -> true | _ -> false) && readStdout hExec = [||])

    // 6. Revoked host still fails with Err Perm before import checks
    check "w14-inst-revoked-perm-first" (
        let hRev = createHost emptyCapabilities
        revokeAll hRev
        match instantiateModule hRev (mkImpMod [
            ("env", "bogus", [], [])
        ]) 1 with Err Perm -> true | _ -> false)

// ============================================================================
// 30. Wave 15: WasmInstance BoundImports + Core Wasm f32/f64 data/bit ops
// ============================================================================

let testWave15 () =
    let f32t = 0x7Duy
    let f64t = 0x7Cuy
    let f32LE (bits: uint32) : byte[] = BitConverter.GetBytes(bits)
    let f64LE (bits: uint64) : byte[] = BitConverter.GetBytes(bits)
    let opF32Const (bits: uint32) = cat [ [| 0x43uy |]; f32LE bits ]
    let opF64Const (bits: uint64) = cat [ [| 0x44uy |]; f64LE bits ]
    let opI64Const (v: int64) =
        let out = ResizeArray<byte>()
        let mutable n = v
        let mutable go = true
        while go do
            let b = int (n &&& 0x7FL)
            n <- n >>> 7
            let signBit = (b &&& 0x40) <> 0
            if (n = 0L && not signBit) || (n = -1L && signBit) then
                out.Add(byte b)
                go <- false
            else
                out.Add(byte (b ||| 0x80))
        cat [ [| 0x42uy |]; out.ToArray() ]
    let opF32Load (align: uint32) (off: uint32) = cat [ [| 0x2Auy |]; lebU32 align; lebU32 off ]
    let opF64Load (align: uint32) (off: uint32) = cat [ [| 0x2Buy |]; lebU32 align; lebU32 off ]
    let opF32Store (align: uint32) (off: uint32) = cat [ [| 0x38uy |]; lebU32 align; lebU32 off ]
    let opF64Store (align: uint32) (off: uint32) = cat [ [| 0x39uy |]; lebU32 align; lebU32 off ]
    let opF32Abs = [| 0x8Buy |]
    let opF32Neg = [| 0x8Cuy |]
    let opF32CopySign = [| 0x98uy |]
    let opF64Abs = [| 0x99uy |]
    let opF64Neg = [| 0x9Auy |]
    let opF64CopySign = [| 0xA6uy |]
    let opI32ReintF32 = [| 0xBCuy |]
    let opI64ReintF64 = [| 0xBDuy |]
    let opF32ReintI32 = [| 0xBEuy |]
    let opF64ReintI64 = [| 0xBFuy |]
    let opIf (bt: byte) = [| 0x04uy; bt |]
    let opElse = [| 0x05uy |]
    let opBlock (bt: byte) = [| 0x02uy; bt |]

    let h = createHost emptyCapabilities

    // Representative IEEE-754 bit patterns
    let f32PosZero = 0x00000000u
    let f32NegZero = 0x80000000u
    let f32PosOneHalf = 0x3FC00000u
    let f32NegTwoQuarter = 0xC0100000u
    let f32PosInf = 0x7F800000u
    let f32NegInf = 0xFF800000u
    let f32PosSNaN = 0x7F800001u
    let f32NegSNaN = 0xFF800042u
    let f32PosQNaN = 0x7FC12345u
    let f32NegQNaN = 0xFFC0DEADu
    let f32Subnorm = 0x00000001u
    let f32HasEndElse = 0x3F050B05u // contains 0x05 (else) and 0x0B (end) bytes!

    let f64PosZero = 0x0000000000000000UL
    let f64NegZero = 0x8000000000000000UL
    let f64PosOneHalf = 0x3FF8000000000000UL
    let f64PosInf = 0x7FF0000000000000UL
    let f64NegInf = 0xFFF0000000000000UL
    let f64PosSNaN = 0x7FF0000000000001UL
    let f64NegSNaN = 0xFFF0000000001234UL
    let f64PosQNaN = 0x7FF8000012345678UL
    let f64NegQNaN = 0xFFF8DEAD0000BEEFUL
    let f64Subnorm = 0x0000000000000001UL
    let f64HasEndElse = 0x3FF0050B050B050BUL // contains 0x05 and 0x0B bytes!

    let runF32 (instrs: byte[]) : WasiResult<WasmRunResult> =
        let w = buildWasm [ funcType [] [ f32t ] ] [] [ 0 ] 1 2 [ expFunc "f" 0 ] [ codeBody [] instrs ] []
        runModule h w "f" [||] 1000 2

    let runF64 (instrs: byte[]) : WasiResult<WasmRunResult> =
        let w = buildWasm [ funcType [] [ f64t ] ] [] [ 0 ] 1 2 [ expFunc "f" 0 ] [ codeBody [] instrs ] []
        runModule h w "f" [||] 1000 2

    let runI32 (ps: byte list) (args: int64[]) (instrs: byte[]) : WasiResult<WasmRunResult> =
        let w = buildWasm [ funcType ps [ i32t ] ] [] [ 0 ] 1 2 [ expFunc "f" 0 ] [ codeBody [] instrs ] []
        runModule h w "f" args 1000 2

    let runI64 (ps: byte list) (args: int64[]) (instrs: byte[]) : WasiResult<WasmRunResult> =
        let w = buildWasm [ funcType ps [ i64t ] ] [] [ 0 ] 1 2 [ expFunc "f" 0 ] [ codeBody [] instrs ] []
        runModule h w "f" args 1000 2

    let okF32Bits (expected: uint32) (r: WasiResult<WasmRunResult>) =
        match r with Ok x -> x.ReturnValue = int64 expected | _ -> false

    let okF64Bits (expected: uint64) (r: WasiResult<WasmRunResult>) =
        match r with Ok x -> x.ReturnValue = int64 expected | _ -> false

    let okI32Bits (expected: uint32) (r: WasiResult<WasmRunResult>) =
        match r with Ok x -> x.ReturnValue = int64 (int expected) | _ -> false

    let okI64Bits (expected: uint64) (r: WasiResult<WasmRunResult>) =
        match r with Ok x -> x.ReturnValue = int64 expected | _ -> false

    // 1. f32.const / f64.const bit-exact preservation (incl. -0.0, +-inf, sNaN, qNaN, subnormal)
    let f32Cases = [ f32PosZero; f32NegZero; f32PosOneHalf; f32NegTwoQuarter; f32PosInf; f32NegInf; f32PosSNaN; f32NegSNaN; f32PosQNaN; f32NegQNaN; f32Subnorm; f32HasEndElse ]
    check "w15-f32-const-all-bits" (f32Cases |> List.forall (fun b -> okF32Bits b (runF32 (opF32Const b))))
    let f64Cases = [ f64PosZero; f64NegZero; f64PosOneHalf; f64PosInf; f64NegInf; f64PosSNaN; f64NegSNaN; f64PosQNaN; f64NegQNaN; f64Subnorm; f64HasEndElse ]
    check "w15-f64-const-all-bits" (f64Cases |> List.forall (fun b -> okF64Bits b (runF64 (opF64Const b))))

    // Truncated f32.const / f64.const immediates trap with Err Inval
    check "w15-f32-const-truncated-trap" (
        match runF32 [| 0x43uy; 0x01uy; 0x02uy |] with Err Inval -> true | _ -> false)
    check "w15-f64-const-truncated-trap" (
        match runF64 [| 0x44uy; 0x01uy; 0x02uy; 0x03uy; 0x04uy; 0x05uy |] with Err Inval -> true | _ -> false)

    // Control-flow scanning skips 0x43/0x44 immediates containing 0x05 (else) / 0x0B (end) bytes
    check "w15-f32-const-in-if-else-scan" (
        let code cond = cat [ opI32Const cond; opIf f32t; opF32Const f32HasEndElse; opElse; opF32Const f32NegSNaN; opEnd ]
        okF32Bits f32HasEndElse (runF32 (code 1)) && okF32Bits f32NegSNaN (runF32 (code 0)))
    check "w15-f64-const-in-if-else-block-scan" (
        let code cond = cat [ opBlock f64t; opI32Const cond; opIf f64t; opF64Const f64HasEndElse; opElse; opF64Const f64NegQNaN; opEnd; opEnd ]
        okF64Bits f64HasEndElse (runF64 (code 1)) && okF64Bits f64NegQNaN (runF64 (code 0)))

    // 2. f32/f64 load & store (incl. unaligned, non-zero offset, LE layout, boundary, OOB traps)
    check "w15-f32-store-load-bit-exact" (
        f32Cases |> List.forall (fun b ->
            let code = cat [ opI32Const 13; opF32Const b; opF32Store 0u 4u; opI32Const 17; opF32Load 0u 0u ]
            match runF32 code with
            | Ok r ->
                r.ReturnValue = int64 b
                && r.Memory.[17] = byte (b &&& 0xFFu)
                && r.Memory.[18] = byte ((b >>> 8) &&& 0xFFu)
                && r.Memory.[19] = byte ((b >>> 16) &&& 0xFFu)
                && r.Memory.[20] = byte ((b >>> 24) &&& 0xFFu)
            | _ -> false))
    check "w15-f64-store-load-bit-exact" (
        f64Cases |> List.forall (fun b ->
            let code = cat [ opI32Const 19; opF64Const b; opF64Store 0u 8u; opI32Const 27; opF64Load 0u 0u ]
            match runF64 code with
            | Ok r ->
                r.ReturnValue = int64 b
                && BitConverter.ToUInt64(r.Memory, 27) = b
            | _ -> false))

    // Exact top-of-page boundary succeeds; 1 byte past traps with Err Fault
    check "w15-f32-mem-exact-boundary" (
        okF32Bits f32NegInf (runF32 (cat [ opI32Const (65536 - 4); opF32Const f32NegInf; opF32Store 2u 0u; opI32Const (65536 - 4); opF32Load 2u 0u ])))
    check "w15-f64-mem-exact-boundary" (
        okF64Bits f64NegQNaN (runF64 (cat [ opI32Const (65536 - 8); opF64Const f64NegQNaN; opF64Store 3u 0u; opI32Const (65536 - 8); opF64Load 3u 0u ])))
    check "w15-f32-mem-oob-traps" (
        let loadOob = runF32 (cat [ opI32Const (65536 - 3); opF32Load 0u 0u ])
        let storeOob = runF32 (cat [ opI32Const (65536 - 3); opF32Const f32PosOneHalf; opF32Store 0u 0u; opF32Const f32PosZero ])
        let wrapOob = runF32 (cat [ opI32Const -1; opF32Load 0u 4u ])
        (match loadOob with Err Fault -> true | _ -> false)
        && (match storeOob with Err Fault -> true | _ -> false)
        && (match wrapOob with Err Fault -> true | _ -> false))
    check "w15-f64-mem-oob-traps" (
        let loadOob = runF64 (cat [ opI32Const (65536 - 7); opF64Load 0u 0u ])
        let storeOob = runF64 (cat [ opI32Const (65536 - 7); opF64Const f64PosOneHalf; opF64Store 0u 0u; opF64Const f64PosZero ])
        let wrapOob = runF64 (cat [ opI32Const -1; opF64Load 0u 8u ])
        (match loadOob with Err Fault -> true | _ -> false)
        && (match storeOob with Err Fault -> true | _ -> false)
        && (match wrapOob with Err Fault -> true | _ -> false))

    // 3. Reinterpretations (i32.reinterpret_f32, f32.reinterpret_i32, i64.reinterpret_f64, f64.reinterpret_i64)
    check "w15-i32-reinterpret-f32" (
        f32Cases |> List.forall (fun b ->
            okI32Bits b (runI32 [] [||] (cat [ opF32Const b; opI32ReintF32 ]))))
    check "w15-f32-reinterpret-i32-roundtrip" (
        f32Cases |> List.forall (fun b ->
            okF32Bits b (runF32 (cat [ opI32Const (int b); opF32ReintI32 ]))
            && okI32Bits b (runI32 [ i32t ] [| int64 (int b) |] (cat [ opLocalGet 0; opF32ReintI32; opI32ReintF32 ]))))
    check "w15-i64-reinterpret-f64" (
        f64Cases |> List.forall (fun b ->
            okI64Bits b (runI64 [] [||] (cat [ opF64Const b; opI64ReintF64 ]))))
    check "w15-f64-reinterpret-i64-roundtrip" (
        f64Cases |> List.forall (fun b ->
            okF64Bits b (runF64 (cat [ opI64Const (int64 b); opF64ReintI64 ]))
            && okI64Bits b (runI64 [ i64t ] [| int64 b |] (cat [ opLocalGet 0; opF64ReintI64; opI64ReintF64 ]))))
    check "w15-reinterpret-underflow-trap" (
        (match runI32 [] [||] opI32ReintF32 with Err Inval -> true | _ -> false)
        && (match runF32 opF32ReintI32 with Err Inval -> true | _ -> false)
        && (match runI64 [] [||] opI64ReintF64 with Err Inval -> true | _ -> false)
        && (match runF64 opF64ReintI64 with Err Inval -> true | _ -> false))

    // 4. Bit-exact sign ops: abs, neg, copysign (preserving exact NaN payloads & -0.0)
    check "w15-f32-abs-bit-exact" (
        okF32Bits f32PosZero (runF32 (cat [ opF32Const f32NegZero; opF32Abs ]))
        && okF32Bits f32PosZero (runF32 (cat [ opF32Const f32PosZero; opF32Abs ]))
        && okF32Bits f32PosInf (runF32 (cat [ opF32Const f32NegInf; opF32Abs ]))
        && okF32Bits f32PosInf (runF32 (cat [ opF32Const f32PosInf; opF32Abs ]))
        && okF32Bits (f32NegSNaN &&& 0x7FFFFFFFu) (runF32 (cat [ opF32Const f32NegSNaN; opF32Abs ]))
        && okF32Bits (f32NegQNaN &&& 0x7FFFFFFFu) (runF32 (cat [ opF32Const f32NegQNaN; opF32Abs ])))
    check "w15-f32-neg-bit-exact" (
        okF32Bits f32NegZero (runF32 (cat [ opF32Const f32PosZero; opF32Neg ]))
        && okF32Bits f32PosZero (runF32 (cat [ opF32Const f32NegZero; opF32Neg ]))
        && okF32Bits f32NegInf (runF32 (cat [ opF32Const f32PosInf; opF32Neg ]))
        && okF32Bits f32PosInf (runF32 (cat [ opF32Const f32NegInf; opF32Neg ]))
        && okF32Bits (f32PosSNaN ||| 0x80000000u) (runF32 (cat [ opF32Const f32PosSNaN; opF32Neg ]))
        && okF32Bits (f32NegQNaN &&& 0x7FFFFFFFu) (runF32 (cat [ opF32Const f32NegQNaN; opF32Neg ])))
    check "w15-f32-copysign-bit-exact" (
        okF32Bits (f32PosOneHalf ||| 0x80000000u) (runF32 (cat [ opF32Const f32PosOneHalf; opF32Const f32NegZero; opF32CopySign ]))
        && okF32Bits f32PosZero (runF32 (cat [ opF32Const f32NegZero; opF32Const f32PosInf; opF32CopySign ]))
        && okF32Bits (f32PosSNaN ||| 0x80000000u) (runF32 (cat [ opF32Const f32PosSNaN; opF32Const f32NegInf; opF32CopySign ]))
        && okF32Bits (f32NegQNaN &&& 0x7FFFFFFFu) (runF32 (cat [ opF32Const f32NegQNaN; opF32Const f32PosZero; opF32CopySign ])))
    check "w15-f64-abs-bit-exact" (
        okF64Bits f64PosZero (runF64 (cat [ opF64Const f64NegZero; opF64Abs ]))
        && okF64Bits f64PosZero (runF64 (cat [ opF64Const f64PosZero; opF64Abs ]))
        && okF64Bits f64PosInf (runF64 (cat [ opF64Const f64NegInf; opF64Abs ]))
        && okF64Bits f64PosInf (runF64 (cat [ opF64Const f64PosInf; opF64Abs ]))
        && okF64Bits (f64NegSNaN &&& 0x7FFFFFFFFFFFFFFFUL) (runF64 (cat [ opF64Const f64NegSNaN; opF64Abs ]))
        && okF64Bits (f64NegQNaN &&& 0x7FFFFFFFFFFFFFFFUL) (runF64 (cat [ opF64Const f64NegQNaN; opF64Abs ])))
    check "w15-f64-neg-bit-exact" (
        okF64Bits f64NegZero (runF64 (cat [ opF64Const f64PosZero; opF64Neg ]))
        && okF64Bits f64PosZero (runF64 (cat [ opF64Const f64NegZero; opF64Neg ]))
        && okF64Bits f64NegInf (runF64 (cat [ opF64Const f64PosInf; opF64Neg ]))
        && okF64Bits f64PosInf (runF64 (cat [ opF64Const f64NegInf; opF64Neg ]))
        && okF64Bits (f64PosSNaN ||| 0x8000000000000000UL) (runF64 (cat [ opF64Const f64PosSNaN; opF64Neg ]))
        && okF64Bits (f64NegQNaN &&& 0x7FFFFFFFFFFFFFFFUL) (runF64 (cat [ opF64Const f64NegQNaN; opF64Neg ])))
    check "w15-f64-copysign-bit-exact" (
        okF64Bits (f64PosOneHalf ||| 0x8000000000000000UL) (runF64 (cat [ opF64Const f64PosOneHalf; opF64Const f64NegZero; opF64CopySign ]))
        && okF64Bits f64PosZero (runF64 (cat [ opF64Const f64NegZero; opF64Const f64PosInf; opF64CopySign ]))
        && okF64Bits (f64PosSNaN ||| 0x8000000000000000UL) (runF64 (cat [ opF64Const f64PosSNaN; opF64Const f64NegInf; opF64CopySign ]))
        && okF64Bits (f64NegQNaN &&& 0x7FFFFFFFFFFFFFFFUL) (runF64 (cat [ opF64Const f64NegQNaN; opF64Const f64PosZero; opF64CopySign ])))

    // 5. callInstanceFunc BoundImports consistency (versioned + unversioned imports, state persistence, revocation)
    check "w15-callinstancefunc-boundimports-consistency" (
        let hIO = createHost { emptyCapabilities with Stdout = Some (createCaptureSink 16); Stderr = Some (createCaptureSink 16) }
        let wasm =
            buildWasm
                [ funcType [ i32t; i32t ] [ i32t ]
                  funcType [ i32t; i32t; i64t ] [ i32t ]
                  funcType [] [ i64t ] ]
                [ impFunc "wasi:cli/stdout@0.2.0" "write" 0
                  impFunc "wasi:cli/stderr" "write" 0 ]
                [ 1; 2 ] 1 2
                [ expFunc "emit_and_stash" 2; expFunc "load_stashed" 3 ]
                [ codeBody [] (cat [
                    opLocalGet 0; opLocalGet 1; opCall 0; opDrop
                    opI32Const 16; opLocalGet 2; opF64ReintI64; opF64Store 3u 0u
                    opLocalGet 0; opLocalGet 1; opCall 1 ])
                  codeBody [] (cat [
                    opI32Const 16; opF64Load 3u 0u; opI64ReintF64 ]) ]
                [ dataSeg 0 (encUtf8 "W15ok") ]
        match instantiateModule hIO wasm 2 with
        | Err _ -> false
        | Ok inst ->
            let r1 = callInstanceFunc inst "emit_and_stash" [| 0L; 3L; int64 f64NegSNaN |] 1000
            let r2 = callInstanceFunc inst "load_stashed" [||] 1000
            let r3 = callInstanceFunc inst "emit_and_stash" [| 3L; 2L; int64 f64PosQNaN |] 1000
            let r4 = callInstanceFunc inst "load_stashed" [||] 1000
            let outOk = decUtf8 (readStdout hIO) = "W15ok" && decUtf8 (readStderr hIO) = "W15ok"
            revokeAll hIO
            let r5 = callInstanceFunc inst "load_stashed" [||] 1000
            (match r1 with Ok x -> x.ReturnValue = 3L | _ -> false)
            && (match r2 with Ok x -> x.ReturnValue = int64 f64NegSNaN | _ -> false)
            && (match r3 with Ok x -> x.ReturnValue = 2L | _ -> false)
            && (match r4 with Ok x -> x.ReturnValue = int64 f64PosQNaN | _ -> false)
            && (match r5 with Err Perm -> true | _ -> false)
            && outOk)

    // Zero-import instance works across repeated callInstanceFunc calls + memory.grow persists
    check "w15-callinstancefunc-zero-imports-grow" (
        let wasm =
            buildWasm
                [ funcType [] [ i32t ] ]
                []
                [ 0 ] 1 3
                [ expFunc "grow1" 0 ]
                [ codeBody [] (cat [ opI32Const 1; [| 0x40uy; 0x00uy |] ]) ]
                []
        match instantiateModule h wasm 3 with
        | Err _ -> false
        | Ok inst ->
            let r1 = callInstanceFunc inst "grow1" [||] 100
            let r2 = callInstanceFunc inst "grow1" [||] 100
            (match r1 with Ok x -> x.ReturnValue = 1L && x.MemorySize = 131072 | _ -> false)
            && (match r2 with Ok x -> x.ReturnValue = 2L && x.MemorySize = 196608 | _ -> false)
            && instanceMemorySize inst = 196608)

// ============================================================================
// 31. Wave 16: f32/f64 IEEE-754 Comparisons & Global Constant Expressions
// ============================================================================

let testWave16 () =
    let f32t = 0x7Duy
    let f64t = 0x7Cuy
    let opF32Const (bits: uint32) = cat [ [| 0x43uy |]; BitConverter.GetBytes(bits) ]
    let opF64Const (bits: uint64) = cat [ [| 0x44uy |]; BitConverter.GetBytes(bits) ]
    let opI64Const (v: int64) =
        let out = ResizeArray<byte>()
        let mutable n = v
        let mutable go = true
        while go do
            let b = int (n &&& 0x7FL)
            n <- n >>> 7
            let signBit = (b &&& 0x40) <> 0
            if (n = 0L && not signBit) || (n = -1L && signBit) then
                out.Add(byte b)
                go <- false
            else
                out.Add(byte (b ||| 0x80))
        cat [ [| 0x42uy |]; out.ToArray() ]
    let opF32Eq = [| 0x5Buy |]
    let opF32Ne = [| 0x5Cuy |]
    let opF32Lt = [| 0x5Duy |]
    let opF32Gt = [| 0x5Euy |]
    let opF32Le = [| 0x5Fuy |]
    let opF32Ge = [| 0x60uy |]
    let opF64Eq = [| 0x61uy |]
    let opF64Ne = [| 0x62uy |]
    let opF64Lt = [| 0x63uy |]
    let opF64Gt = [| 0x64uy |]
    let opF64Le = [| 0x65uy |]
    let opF64Ge = [| 0x66uy |]
    let opGlobalGet (idx: uint32) = cat [ [| 0x23uy |]; lebU32 idx ]
    let opGlobalSet (idx: uint32) = cat [ [| 0x24uy |]; lebU32 idx ]
    let opReintF32 = [| 0xBEuy |]
    let opReintF64 = [| 0xBFuy |]
    let opReintI32F32 = [| 0xBCuy |]
    let opReintI64F64 = [| 0xBDuy |]

    let buildWasmWithGlobals
        (types: byte[] list)
        (globals: byte[] list)
        (funcs: int list)
        (minP: int)
        (maxP: int)
        (exports: byte[] list)
        (codes: byte[] list)
        (datas: byte[] list)
        : byte[] =
        cat [
            [| 0x00uy; 0x61uy; 0x73uy; 0x6Duy; 0x01uy; 0x00uy; 0x00uy; 0x00uy |]
            sec 1uy (vec types)
            sec 3uy (vec (funcs |> List.map (uint32 >> lebU32)))
            (if maxP > 0 then memSec minP maxP else [||])
            (if globals.IsEmpty then [||] else sec 6uy (vec globals))
            sec 7uy (vec exports)
            sec 10uy (vec codes)
            (if datas.IsEmpty then [||] else sec 11uy (vec datas))
        ]

    let h = createHost emptyCapabilities

    // --- A. Pure integer IEEE-754 f32 comparisons (0x5B..0x60) ---
    // (rank, bits): -0.0 and +0.0 share rank 5
    let f32Ordered = [|
        (0, 0xFF800000u) // -inf
        (1, 0xFF7FFFFFu) // -max normal
        (2, 0xBFC00000u) // -1.5
        (3, 0xBF800000u) // -1.0
        (4, 0x80000001u) // -min subnormal
        (5, 0x80000000u) // -0.0
        (5, 0x00000000u) // +0.0
        (6, 0x00000001u) // +min subnormal
        (7, 0x3F800000u) // +1.0
        (8, 0x3FC00000u) // +1.5
        (9, 0x7F7FFFFFu) // +max normal
        (10, 0x7F800000u) // +inf
    |]
    let f32NaNs = [|
        0x7F800001u // +sNaN
        0xFF800042u // -sNaN
        0x7FC00000u // canonical +qNaN
        0x7FC12345u // +qNaN payload
        0xFFC0DEADu // -qNaN payload
        0x7FFFFFFFu // +qNaN max mantissa
    |]

    let f32CmpWasm =
        let mkBody op = codeBody [] (cat [ opLocalGet 0; opReintF32; opLocalGet 1; opReintF32; op ])
        buildWasm
            [ funcType [ i32t; i32t ] [ i32t ] ]
            []
            [ 0; 0; 0; 0; 0; 0 ]
            0 0
            [ expFunc "eq" 0; expFunc "ne" 1; expFunc "lt" 2; expFunc "gt" 3; expFunc "le" 4; expFunc "ge" 5 ]
            [ mkBody opF32Eq; mkBody opF32Ne; mkBody opF32Lt; mkBody opF32Gt; mkBody opF32Le; mkBody opF32Ge ]
            []

    match instantiateModule h f32CmpWasm 1 with
    | Err e -> check (sprintf "w16-f32-cmp-inst (%A)" e) false
    | Ok inst ->
        let callOp name a b =
            match callInstanceFunc inst name [| int64 (int a); int64 (int b) |] 1000 with
            | Ok r -> int r.ReturnValue
            | Err _ -> -1
        let mutable allOrdOk = true
        for (ra, a) in f32Ordered do
            for (rb, b) in f32Ordered do
                if callOp "eq" a b <> (if ra = rb then 1 else 0) then allOrdOk <- false
                if callOp "ne" a b <> (if ra <> rb then 1 else 0) then allOrdOk <- false
                if callOp "lt" a b <> (if ra < rb then 1 else 0) then allOrdOk <- false
                if callOp "gt" a b <> (if ra > rb then 1 else 0) then allOrdOk <- false
                if callOp "le" a b <> (if ra <= rb then 1 else 0) then allOrdOk <- false
                if callOp "ge" a b <> (if ra >= rb then 1 else 0) then allOrdOk <- false
        check "w16-f32-cmp-all-ordered-pairs" allOrdOk
        check "w16-f32-cmp-signed-zero" (
            callOp "eq" 0x80000000u 0x00000000u = 1
            && callOp "eq" 0x00000000u 0x80000000u = 1
            && callOp "ne" 0x80000000u 0x00000000u = 0
            && callOp "lt" 0x80000000u 0x00000000u = 0
            && callOp "gt" 0x80000000u 0x00000000u = 0
            && callOp "le" 0x80000000u 0x00000000u = 1
            && callOp "ge" 0x80000000u 0x00000000u = 1)
        let mutable allNanOk = true
        for n in f32NaNs do
            for (_, v) in f32Ordered do
                for (a, b) in [ (n, v); (v, n) ] do
                    if callOp "eq" a b <> 0 then allNanOk <- false
                    if callOp "ne" a b <> 1 then allNanOk <- false
                    if callOp "lt" a b <> 0 then allNanOk <- false
                    if callOp "gt" a b <> 0 then allNanOk <- false
                    if callOp "le" a b <> 0 then allNanOk <- false
                    if callOp "ge" a b <> 0 then allNanOk <- false
            for m in f32NaNs do
                if callOp "eq" n m <> 0 then allNanOk <- false
                if callOp "ne" n m <> 1 then allNanOk <- false
                if callOp "lt" n m <> 0 then allNanOk <- false
                if callOp "gt" n m <> 0 then allNanOk <- false
                if callOp "le" n m <> 0 then allNanOk <- false
                if callOp "ge" n m <> 0 then allNanOk <- false
        check "w16-f32-cmp-all-nan-pairs" allNanOk

    // --- B. Pure integer IEEE-754 f64 comparisons (0x61..0x66) ---
    let f64Ordered = [|
        (0, 0xFFF0000000000000UL) // -inf
        (1, 0xFFEFFFFFFFFFFFFFUL) // -max normal
        (2, 0xBFF8000000000000UL) // -1.5
        (3, 0xBFF0000000000000UL) // -1.0
        (4, 0x8000000000000001UL) // -min subnormal
        (5, 0x8000000000000000UL) // -0.0
        (5, 0x0000000000000000UL) // +0.0
        (6, 0x0000000000000001UL) // +min subnormal
        (7, 0x3FF0000000000000UL) // +1.0
        (8, 0x3FF8000000000000UL) // +1.5
        (9, 0x7FEFFFFFFFFFFFFFUL) // +max normal
        (10, 0x7FF0000000000000UL) // +inf
    |]
    let f64NaNs = [|
        0x7FF0000000000001UL // +sNaN
        0xFFF0000000001234UL // -sNaN
        0x7FF8000000000000UL // canonical +qNaN
        0x7FF8000012345678UL // +qNaN payload
        0xFFF8DEAD0000BEEFUL // -qNaN payload
        0x7FFFFFFFFFFFFFFFUL // +qNaN max mantissa
    |]

    let f64CmpWasm =
        let mkBody op = codeBody [] (cat [ opLocalGet 0; opReintF64; opLocalGet 1; opReintF64; op ])
        buildWasm
            [ funcType [ i64t; i64t ] [ i32t ] ]
            []
            [ 0; 0; 0; 0; 0; 0 ]
            0 0
            [ expFunc "eq" 0; expFunc "ne" 1; expFunc "lt" 2; expFunc "gt" 3; expFunc "le" 4; expFunc "ge" 5 ]
            [ mkBody opF64Eq; mkBody opF64Ne; mkBody opF64Lt; mkBody opF64Gt; mkBody opF64Le; mkBody opF64Ge ]
            []

    match instantiateModule h f64CmpWasm 1 with
    | Err e -> check (sprintf "w16-f64-cmp-inst (%A)" e) false
    | Ok inst ->
        let callOp name a b =
            match callInstanceFunc inst name [| int64 a; int64 b |] 1000 with
            | Ok r -> int r.ReturnValue
            | Err _ -> -1
        let mutable allOrdOk = true
        for (ra, a) in f64Ordered do
            for (rb, b) in f64Ordered do
                if callOp "eq" a b <> (if ra = rb then 1 else 0) then allOrdOk <- false
                if callOp "ne" a b <> (if ra <> rb then 1 else 0) then allOrdOk <- false
                if callOp "lt" a b <> (if ra < rb then 1 else 0) then allOrdOk <- false
                if callOp "gt" a b <> (if ra > rb then 1 else 0) then allOrdOk <- false
                if callOp "le" a b <> (if ra <= rb then 1 else 0) then allOrdOk <- false
                if callOp "ge" a b <> (if ra >= rb then 1 else 0) then allOrdOk <- false
        check "w16-f64-cmp-all-ordered-pairs" allOrdOk
        check "w16-f64-cmp-signed-zero" (
            callOp "eq" 0x8000000000000000UL 0x0000000000000000UL = 1
            && callOp "eq" 0x0000000000000000UL 0x8000000000000000UL = 1
            && callOp "ne" 0x8000000000000000UL 0x0000000000000000UL = 0
            && callOp "lt" 0x8000000000000000UL 0x0000000000000000UL = 0
            && callOp "gt" 0x8000000000000000UL 0x0000000000000000UL = 0
            && callOp "le" 0x8000000000000000UL 0x0000000000000000UL = 1
            && callOp "ge" 0x8000000000000000UL 0x0000000000000000UL = 1)
        let mutable allNanOk = true
        for n in f64NaNs do
            for (_, v) in f64Ordered do
                for (a, b) in [ (n, v); (v, n) ] do
                    if callOp "eq" a b <> 0 then allNanOk <- false
                    if callOp "ne" a b <> 1 then allNanOk <- false
                    if callOp "lt" a b <> 0 then allNanOk <- false
                    if callOp "gt" a b <> 0 then allNanOk <- false
                    if callOp "le" a b <> 0 then allNanOk <- false
                    if callOp "ge" a b <> 0 then allNanOk <- false
            for m in f64NaNs do
                if callOp "eq" n m <> 0 then allNanOk <- false
                if callOp "ne" n m <> 1 then allNanOk <- false
                if callOp "lt" n m <> 0 then allNanOk <- false
                if callOp "gt" n m <> 0 then allNanOk <- false
                if callOp "le" n m <> 0 then allNanOk <- false
                if callOp "ge" n m <> 0 then allNanOk <- false
        check "w16-f64-cmp-all-nan-pairs" allNanOk

    // Stack underflow traps for f32/f64 comparisons
    check "w16-cmp-underflow-traps" (
        let mkOne op = buildWasm [ funcType [] [ i32t ] ] [] [ 0 ] 0 0 [ expFunc "f" 0 ] [ codeBody [] (cat [ opF32Const 0u; op ]) ] []
        let mkOne64 op = buildWasm [ funcType [] [ i32t ] ] [] [ 0 ] 0 0 [ expFunc "f" 0 ] [ codeBody [] (cat [ opF64Const 0UL; op ]) ] []
        [ opF32Eq; opF32Ne; opF32Lt; opF32Gt; opF32Le; opF32Ge ]
        |> List.forall (fun op -> match runModule h (mkOne op) "f" [||] 100 1 with Err Inval -> true | _ -> false)
        && ([ opF64Eq; opF64Ne; opF64Lt; opF64Gt; opF64Le; opF64Ge ]
            |> List.forall (fun op -> match runModule h (mkOne64 op) "f" [||] 100 1 with Err Inval -> true | _ -> false)))

    // --- C. f32/f64 constant-expression global initializers (const + mut + global.get) ---
    let gF32ConstBits = 0x3F050B05u // contains 0x05/0x0B bytes
    let gF32NegSNaN = 0xFF800042u
    let gF64ConstBits = 0xFFF8DEAD050B050BUL // negative qNaN containing 0x05/0x0B bytes
    let gF64NegZero = 0x8000000000000000UL
    let gF32Subnorm = 0x00000001u
    let gF64PosInf = 0x7FF0000000000000UL

    let globalsWasm =
        buildWasmWithGlobals
            [ funcType [] [ i32t ]
              funcType [ i32t ] []
              funcType [] [ i64t ]
              funcType [ i64t ] [] ]
            [ cat [ [| f32t; 0x00uy |]; opF32Const gF32ConstBits; [| 0x0Buy |] ]       // 0: const f32
              cat [ [| f32t; 0x00uy |]; opGlobalGet 0u; [| 0x0Buy |] ]                 // 1: const f32 = global.get 0
              cat [ [| f32t; 0x01uy |]; opGlobalGet 1u; [| 0x0Buy |] ]                 // 2: mut f32 = global.get 1 (chain)
              cat [ [| f32t; 0x00uy |]; opF32Const gF32NegSNaN; [| 0x0Buy |] ]         // 3: const f32 sNaN
              cat [ [| f64t; 0x00uy |]; opF64Const gF64ConstBits; [| 0x0Buy |] ]       // 4: const f64 qNaN
              cat [ [| f64t; 0x00uy |]; opGlobalGet 4u; [| 0x0Buy |] ]                 // 5: const f64 = global.get 4
              cat [ [| f64t; 0x01uy |]; opGlobalGet 5u; [| 0x0Buy |] ]                 // 6: mut f64 = global.get 5 (chain)
              cat [ [| f64t; 0x00uy |]; opF64Const gF64NegZero; [| 0x0Buy |] ]         // 7: const f64 -0.0
              cat [ [| i32t; 0x00uy |]; opI32Const 123; [| 0x0Buy |] ]                 // 8: const i32
              cat [ [| i32t; 0x01uy |]; opGlobalGet 8u; [| 0x0Buy |] ]                 // 9: mut i32 = global.get 8
              cat [ [| i64t; 0x00uy |]; opI64Const -9876543210L; [| 0x0Buy |] ]        // 10: const i64
              cat [ [| i64t; 0x01uy |]; opGlobalGet 10u; [| 0x0Buy |] ] ]              // 11: mut i64 = global.get 10
            [ 0; 0; 1; 0; 1; 2; 2; 3; 2; 3; 0; 0; 2 ]
            0 0
            [ expFunc "get_f32_c" 0; expFunc "get_f32_m" 1; expFunc "set_f32_m" 2; expFunc "get_f32_snan" 3; expFunc "bad_set_f32_c" 4
              expFunc "get_f64_c" 5; expFunc "get_f64_m" 6; expFunc "set_f64_m" 7; expFunc "get_f64_nz" 8; expFunc "bad_set_f64_c" 9
              expFunc "get_i32_m" 10; expFunc "bad_set_i32_c" 11; expFunc "get_i64_m" 12 ]
            [ codeBody [] (cat [ opGlobalGet 1u; opReintI32F32 ])
              codeBody [] (cat [ opGlobalGet 2u; opReintI32F32 ])
              codeBody [] (cat [ opLocalGet 0; opReintF32; opGlobalSet 2u ])
              codeBody [] (cat [ opGlobalGet 3u; opReintI32F32 ])
              codeBody [] (cat [ opLocalGet 0; opReintF32; opGlobalSet 0u ])
              codeBody [] (cat [ opGlobalGet 5u; opReintI64F64 ])
              codeBody [] (cat [ opGlobalGet 6u; opReintI64F64 ])
              codeBody [] (cat [ opLocalGet 0; opReintF64; opGlobalSet 6u ])
              codeBody [] (cat [ opGlobalGet 7u; opReintI64F64 ])
              codeBody [] (cat [ opLocalGet 0; opReintF64; opGlobalSet 4u ])
              codeBody [] (opGlobalGet 9u)
              codeBody [] (cat [ opI32Const 7; opGlobalSet 8u ])
              codeBody [] (opGlobalGet 11u) ]
            []

    match instantiateModule h globalsWasm 1 with
    | Err e -> check (sprintf "w16-globals-inst (%A)" e) false
    | Ok inst ->
        check "w16-f32-globals-init-bits" (
            (match callInstanceFunc inst "get_f32_c" [||] 100 with Ok r -> r.ReturnValue = int64 (int gF32ConstBits) | _ -> false)
            && (match callInstanceFunc inst "get_f32_m" [||] 100 with Ok r -> r.ReturnValue = int64 (int gF32ConstBits) | _ -> false)
            && (match callInstanceFunc inst "get_f32_snan" [||] 100 with Ok r -> r.ReturnValue = int64 (int gF32NegSNaN) | _ -> false))
        check "w16-f32-globals-mut-set-persists" (
            (match callInstanceFunc inst "set_f32_m" [| int64 (int gF32Subnorm) |] 100 with Ok _ -> true | _ -> false)
            && (match callInstanceFunc inst "get_f32_m" [||] 100 with Ok r -> r.ReturnValue = int64 (int gF32Subnorm) | _ -> false)
            && (match callInstanceFunc inst "get_f32_c" [||] 100 with Ok r -> r.ReturnValue = int64 (int gF32ConstBits) | _ -> false))
        check "w16-f64-globals-init-bits" (
            (match callInstanceFunc inst "get_f64_c" [||] 100 with Ok r -> r.ReturnValue = int64 gF64ConstBits | _ -> false)
            && (match callInstanceFunc inst "get_f64_m" [||] 100 with Ok r -> r.ReturnValue = int64 gF64ConstBits | _ -> false)
            && (match callInstanceFunc inst "get_f64_nz" [||] 100 with Ok r -> r.ReturnValue = int64 gF64NegZero | _ -> false))
        check "w16-f64-globals-mut-set-persists" (
            (match callInstanceFunc inst "set_f64_m" [| int64 gF64PosInf |] 100 with Ok _ -> true | _ -> false)
            && (match callInstanceFunc inst "get_f64_m" [||] 100 with Ok r -> r.ReturnValue = int64 gF64PosInf | _ -> false)
            && (match callInstanceFunc inst "get_f64_c" [||] 100 with Ok r -> r.ReturnValue = int64 gF64ConstBits | _ -> false))
        check "w16-i32-i64-globalget-init" (
            (match callInstanceFunc inst "get_i32_m" [||] 100 with Ok r -> r.ReturnValue = 123L | _ -> false)
            && (match callInstanceFunc inst "get_i64_m" [||] 100 with Ok r -> r.ReturnValue = -9876543210L | _ -> false))
        check "w16-global-set-const-traps" (
            (match callInstanceFunc inst "bad_set_f32_c" [| 0L |] 100 with Err Inval -> true | _ -> false)
            && (match callInstanceFunc inst "bad_set_f64_c" [| 0L |] 100 with Err Inval -> true | _ -> false)
            && (match callInstanceFunc inst "bad_set_i32_c" [||] 100 with Err Inval -> true | _ -> false))

    // --- D. Section 6 validation rejections & strictly i32 data offsets ---
    let expectReject (name: string) (globals: byte[] list) (datas: byte[] list) =
        let w = buildWasmWithGlobals [ funcType [] [] ] globals [ 0 ] (if datas.IsEmpty then 0 else 1) (if datas.IsEmpty then 0 else 1) [ expFunc "f" 0 ] [ codeBody [] [||] ] datas
        check name (match instantiateModule h w 1 with Err Inval -> true | _ -> false)

    expectReject "w16-global-get-mut-rejected"
        [ cat [ [| f32t; 0x01uy |]; opF32Const 0x3F800000u; [| 0x0Buy |] ]
          cat [ [| f32t; 0x00uy |]; opGlobalGet 0u; [| 0x0Buy |] ] ] []
    expectReject "w16-global-get-self-rejected"
        [ cat [ [| f32t; 0x00uy |]; opGlobalGet 0u; [| 0x0Buy |] ] ] []
    expectReject "w16-global-get-forward-rejected"
        [ cat [ [| f64t; 0x00uy |]; opGlobalGet 1u; [| 0x0Buy |] ]
          cat [ [| f64t; 0x00uy |]; opF64Const 0UL; [| 0x0Buy |] ] ] []
    expectReject "w16-global-get-type-mismatch-rejected"
        [ cat [ [| f32t; 0x00uy |]; opF32Const 0u; [| 0x0Buy |] ]
          cat [ [| f64t; 0x00uy |]; opGlobalGet 0u; [| 0x0Buy |] ] ] []
    expectReject "w16-global-f32-i32const-rejected"
        [ cat [ [| f32t; 0x00uy |]; opI32Const 0; [| 0x0Buy |] ] ] []
    expectReject "w16-global-f64-f32const-rejected"
        [ cat [ [| f64t; 0x00uy |]; opF32Const 0u; [| 0x0Buy |] ] ] []
    expectReject "w16-global-f32-truncated-rejected"
        [ [| f32t; 0x00uy; 0x43uy; 0x01uy; 0x02uy |] ] []
    expectReject "w16-global-f64-missing-end-rejected"
        [ cat [ [| f64t; 0x00uy |]; opF64Const 0x3FF0000000000000UL ] ] []
    expectReject "w16-global-invalid-mut-rejected"
        [ cat [ [| f32t; 0x02uy |]; opF32Const 0u; [| 0x0Buy |] ] ] []

    // Data segment offsets stay strictly i32.const (reject f32.const, f64.const, i64.const, global.get)
    expectReject "w16-data-offset-f32-rejected"
        [] [ cat [ [| 0x00uy |]; opF32Const 0u; [| 0x0Buy |]; lebU32 1u; [| 0xAAuy |] ] ]
    expectReject "w16-data-offset-f64-rejected"
        [] [ cat [ [| 0x00uy |]; opF64Const 0UL; [| 0x0Buy |]; lebU32 1u; [| 0xAAuy |] ] ]
    expectReject "w16-data-offset-i64-rejected"
        [] [ cat [ [| 0x00uy |]; opI64Const 0L; [| 0x0Buy |]; lebU32 1u; [| 0xAAuy |] ] ]
    expectReject "w16-data-offset-globalget-rejected"
        [ cat [ [| i32t; 0x00uy |]; opI32Const 0; [| 0x0Buy |] ] ]
        [ cat [ [| 0x00uy |]; opGlobalGet 0u; [| 0x0Buy |]; lebU32 1u; [| 0xAAuy |] ] ]

// ============================================================================
// Wave 17: Bulk memory (memory.copy / memory.fill) & table / elem / call_indirect
// ============================================================================

let testWave17 () =
    let opI64Const (v: int64) =
        let out = ResizeArray<byte>()
        let mutable n = v
        let mutable go = true
        while go do
            let b = int (n &&& 0x7FL)
            n <- n >>> 7
            let signBit = (b &&& 0x40) <> 0
            if (n = 0L && not signBit) || (n = -1L && signBit) then
                out.Add(byte b)
                go <- false
            else
                out.Add(byte (b ||| 0x80))
        cat [ [| 0x42uy |]; out.ToArray() ]
    let opMemCopy (dstIdx: byte) (srcIdx: byte) = [| 0xFCuy; 0x0Auy; dstIdx; srcIdx |]
    let opMemFill (dstIdx: byte) = [| 0xFCuy; 0x0Buy; dstIdx |]
    let opMemGrow = [| 0x40uy; 0x00uy |]
    let opCallIndirect (typeIdx: uint32) (tableIdx: uint32) = cat [ [| 0x11uy |]; lebU32 typeIdx; lebU32 tableIdx ]
    let opIf (bt: byte) = [| 0x04uy; bt |]
    let opElse = [| 0x05uy |]
    let opEnd = [| 0x0Buy |]
    let opBlock (bt: byte) = [| 0x02uy; bt |]
    let opBr (d: uint32) = cat [ [| 0x0Cuy |]; lebU32 d ]
    let opI32Add = [| 0x6Auy |]
    let opI32Sub = [| 0x6Buy |]
    let opI32Mul = [| 0x6Cuy |]
    let opI32LeS = [| 0x4Cuy |]
    let opI32Store8 off = cat [ [| 0x3Auy; 0x00uy |]; lebU32 (uint32 off) ]
    let opI64Add = [| 0x7Cuy |]
    let opI64Sub = [| 0x7Duy |]
    let opExtendI32U = [| 0xADuy |]
    let opDrop = [| 0x1Auy |]

    let tableSec (minT: uint32) (maxTOpt: uint32 option) =
        match maxTOpt with
        | None -> sec 4uy (vec [ cat [ [| 0x70uy; 0x00uy |]; lebU32 minT ] ])
        | Some mx -> sec 4uy (vec [ cat [ [| 0x70uy; 0x01uy |]; lebU32 minT; lebU32 mx ] ])

    let elemSeg (off: int) (funcIdxs: uint32 list) =
        cat [ [| 0x00uy |]; opI32Const off; [| 0x0Buy |]; vec (funcIdxs |> List.map lebU32) ]

    let dataSeg (off: int) (bs: byte[]) =
        cat [ [| 0x00uy |]; opI32Const off; [| 0x0Buy |]; lebU32 (uint32 bs.Length); bs ]

    let buildFullWasm
        (types: byte[] list)
        (imports: byte[] list)
        (funcs: int list)
        (tableSecBytes: byte[])
        (minP: int)
        (maxP: int)
        (exports: byte[] list)
        (elems: byte[] list)
        (dataCountBytes: byte[])
        (codes: byte[] list)
        (datas: byte[] list)
        : byte[] =
        cat [
            [| 0x00uy; 0x61uy; 0x73uy; 0x6Duy; 0x01uy; 0x00uy; 0x00uy; 0x00uy |]
            sec 1uy (vec types)
            (if imports.IsEmpty then [||] else sec 2uy (vec imports))
            sec 3uy (vec (funcs |> List.map (uint32 >> lebU32)))
            tableSecBytes
            (if maxP > 0 then memSec minP maxP else [||])
            sec 7uy (vec exports)
            (if elems.IsEmpty then [||] else sec 9uy (vec elems))
            dataCountBytes
            sec 10uy (vec codes)
            (if datas.IsEmpty then [||] else sec 11uy (vec datas))
        ]

    let h = createHost emptyCapabilities

    // --- A. Bulk memory: memory.copy (0xFC 0x0A) & memory.fill (0xFC 0x0B) ---
    let bulkWasm =
        buildFullWasm
            [ funcType [ i32t; i32t; i32t ] []      // 0: (dst, src/val, len) -> ()
              funcType [ i32t ] [ i32t ]            // 1: (delta) -> prevPages
              funcType [ i32t ] [ i32t ] ]          // 2: (cond) -> i32
            []
            [ 0; 0; 1; 2; 2; 0; 0 ]
            [||]
            1 2
            [ expFunc "cpy" 0; expFunc "fill" 1; expFunc "grow" 2
              expFunc "fill_in_if" 3; expFunc "cpy_skip_bad" 4
              expFunc "bad_cpy_res" 5; expFunc "bad_fill_res" 6 ]
            []
            (sec 12uy (lebU32 1u))
            [ codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opLocalGet 2; opMemCopy 0uy 0uy ])
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opLocalGet 2; opMemFill 0uy ])
              codeBody [] (cat [ opLocalGet 0; opMemGrow ])
              // memory.fill (contains 0x0B!) in BOTH branches of if/else, plus block
              codeBody [] (cat [
                  opBlock i32t
                  opLocalGet 0
                  opIf 0x40uy
                  opI32Const 16; opI32Const 0x5A; opI32Const 4; opMemFill 0uy
                  opI32Const 111; opBr 1u
                  opElse
                  opI32Const 16; opI32Const 0xA5; opI32Const 4; opMemFill 0uy
                  opI32Const 222; opBr 1u
                  opEnd
                  opI32Const 999
                  opEnd ])
              // untaken if contains memory.copy with 0x05/0x0B as reserved bytes -> must skip cleanly
              codeBody [] (cat [
                  opLocalGet 0
                  opIf i32t
                  opI32Const 0; opI32Const 0; opI32Const 0; opMemCopy 0x05uy 0x0Buy
                  opI32Const 1
                  opElse
                  opI32Const 77
                  opEnd ])
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opLocalGet 2; opMemCopy 1uy 0uy ])
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opLocalGet 2; opMemFill 1uy ]) ]
            [ dataSeg 0 [| 0uy; 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy; 9uy |] ]

    match instantiateModule h bulkWasm 2 with
    | Err e -> check (sprintf "w17-bulk-inst (%A)" e) false
    | Ok inst ->
        let mem = instanceMemory inst
        // 1. Forward non-overlapping copy
        check "w17-memcopy-forward-disjoint" (
            match callInstanceFunc inst "cpy" [| 20L; 0L; 10L |] 1000 with
            | Ok _ -> mem.[20..29] = [| 0uy; 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy; 9uy |]
            | Err _ -> false)
        // 2. Backward non-overlapping copy
        check "w17-memcopy-backward-disjoint" (
            match callInstanceFunc inst "cpy" [| 40L; 20L; 10L |] 1000 with
            | Ok _ -> mem.[40..49] = [| 0uy; 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy; 9uy |]
            | Err _ -> false)
        // 3. Forward overlapping copy (dst < src): copy [2..9] (8B) to [0..7]
        check "w17-memcopy-forward-overlap" (
            match callInstanceFunc inst "cpy" [| 0L; 2L; 8L |] 1000 with
            | Ok _ -> mem.[0..9] = [| 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy; 9uy; 8uy; 9uy |]
            | Err _ -> false)
        // 4. Backward overlapping copy (dst > src): copy [20..27] (8B) to [23..30]
        check "w17-memcopy-backward-overlap" (
            match callInstanceFunc inst "cpy" [| 23L; 20L; 8L |] 1000 with
            | Ok _ -> mem.[20..30] = [| 0uy; 1uy; 2uy; 0uy; 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy |]
            | Err _ -> false)
        // 5. Equal src = dst
        check "w17-memcopy-equal" (
            match callInstanceFunc inst "cpy" [| 40L; 40L; 10L |] 1000 with
            | Ok _ -> mem.[40..49] = [| 0uy; 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy; 9uy |]
            | Err _ -> false)
        // 6. Zero-length boundary rules
        check "w17-memcopy-zero-len" (
            (match callInstanceFunc inst "cpy" [| 0L; 0L; 0L |] 1000 with Ok _ -> true | _ -> false)
            && (match callInstanceFunc inst "cpy" [| 65536L; 65536L; 0L |] 1000 with Ok _ -> true | _ -> false)
            && (match callInstanceFunc inst "cpy" [| 65537L; 0L; 0L |] 1000 with Err Fault -> true | _ -> false)
            && (match callInstanceFunc inst "cpy" [| 0L; 65537L; 0L |] 1000 with Err Fault -> true | _ -> false))
        // 7. Exact end-of-memory copy + OOB + uint32 overflow wraparound
        check "w17-memcopy-exact-and-oob" (
            (match callInstanceFunc inst "cpy" [| 65532L; 40L; 4L |] 1000 with
             | Ok _ -> mem.[65532..65535] = [| 0uy; 1uy; 2uy; 3uy |]
             | Err _ -> false)
            && (match callInstanceFunc inst "cpy" [| 65533L; 40L; 4L |] 1000 with Err Fault -> true | _ -> false)
            && (match callInstanceFunc inst "cpy" [| 0L; 65533L; 4L |] 1000 with Err Fault -> true | _ -> false)
            && (match callInstanceFunc inst "cpy" [| int64 0xFFFFFFFFu; 0L; 1L |] 1000 with Err Fault -> true | _ -> false)
            && (match callInstanceFunc inst "cpy" [| 0L; int64 0xFFFFFFFFu; 1L |] 1000 with Err Fault -> true | _ -> false)
            && (match callInstanceFunc inst "cpy" [| 0L; int64 0xFFFF0000u; 0x20000L |] 1000 with Err Fault -> true | _ -> false))
        // 8. Reserved index validation
        check "w17-memcopy-fill-reserved-nonzero" (
            (match callInstanceFunc inst "bad_cpy_res" [| 0L; 0L; 0L |] 1000 with Err Inval -> true | _ -> false)
            && (match callInstanceFunc inst "bad_fill_res" [| 0L; 0L; 0L |] 1000 with Err Inval -> true | _ -> false))
        // 9. memory.fill normal + byte mask + zero-len + exact boundary + OOB + overflow
        check "w17-memfill-normal-and-mask" (
            match callInstanceFunc inst "fill" [| 100L; 0x123456ABL; 5L |] 1000 with
            | Ok _ -> mem.[100..104] = [| 0xABuy; 0xABuy; 0xABuy; 0xABuy; 0xABuy |] && mem.[105] = 0uy
            | Err _ -> false)
        check "w17-memfill-zero-and-boundary" (
            (match callInstanceFunc inst "fill" [| 100L; 0xFFL; 0L |] 1000 with Ok _ -> mem.[100] = 0xABuy | _ -> false)
            && (match callInstanceFunc inst "fill" [| 65536L; 0xFFL; 0L |] 1000 with Ok _ -> true | _ -> false)
            && (match callInstanceFunc inst "fill" [| 65537L; 0xFFL; 0L |] 1000 with Err Fault -> true | _ -> false)
            && (match callInstanceFunc inst "fill" [| 65532L; 0x7EL; 4L |] 1000 with
                | Ok _ -> mem.[65532..65535] = [| 0x7Euy; 0x7Euy; 0x7Euy; 0x7Euy |]
                | Err _ -> false)
            && (match callInstanceFunc inst "fill" [| 65533L; 0x7EL; 4L |] 1000 with Err Fault -> true | _ -> false)
            && (match callInstanceFunc inst "fill" [| int64 0xFFFFFFFFu; 1L; 1L |] 1000 with Err Fault -> true | _ -> false)
            && (match callInstanceFunc inst "fill" [| int64 0xFFFFFFFEu; 1L; 4L |] 1000 with Err Fault -> true | _ -> false))
        // 10. findMatchingElseOrEnd with 0x0B inside memory.fill and 0x05/0x0B in untaken memory.copy
        check "w17-bulk-if-skip-05-0b" (
            (match callInstanceFunc inst "fill_in_if" [| 1L |] 1000 with
             | Ok r -> r.ReturnValue = 111L && mem.[16..19] = [| 0x5Auy; 0x5Auy; 0x5Auy; 0x5Auy |]
             | Err _ -> false)
            && (match callInstanceFunc inst "fill_in_if" [| 0L |] 1000 with
                | Ok r -> r.ReturnValue = 222L && mem.[16..19] = [| 0xA5uy; 0xA5uy; 0xA5uy; 0xA5uy |]
                | Err _ -> false)
            && (match callInstanceFunc inst "cpy_skip_bad" [| 0L |] 1000 with Ok r -> r.ReturnValue = 77L | _ -> false)
            && (match callInstanceFunc inst "cpy_skip_bad" [| 1L |] 1000 with Err Inval -> true | _ -> false))
        // 11. Works across memory.grow
        check "w17-bulk-after-memgrow" (
            (match callInstanceFunc inst "grow" [| 1L |] 1000 with Ok r -> r.ReturnValue = 1L | _ -> false)
            && (match callInstanceFunc inst "fill" [| 65536L; 0xCDL; 8L |] 1000 with
                | Ok _ -> mem.[65536..65543] = Array.create 8 0xCDuy
                | Err _ -> false)
            && (match callInstanceFunc inst "cpy" [| 65544L; 65536L; 8L |] 1000 with
                | Ok _ -> mem.[65544..65551] = Array.create 8 0xCDuy
                | Err _ -> false))

    // Bulk memory error cases: no memory, truncated reserved bytes, stack underflow, unknown 0xFC sub-op
    let noMemBulk =
        buildFullWasm
            [ funcType [] [] ] [] [ 0; 0; 0; 0; 0; 0 ] [||] 0 0
            [ expFunc "cpy_nomem" 0; expFunc "fill_nomem" 1
              expFunc "cpy_trunc" 2; expFunc "fill_trunc" 3
              expFunc "fc_unknown" 4; expFunc "cpy_underflow" 5 ]
            [] [||]
            [ codeBody [] (cat [ opI32Const 0; opI32Const 0; opI32Const 0; opMemCopy 0uy 0uy ])
              codeBody [] (cat [ opI32Const 0; opI32Const 0; opI32Const 0; opMemFill 0uy ])
              codeBody [] [| 0xFCuy; 0x0Auy; 0x00uy |]
              codeBody [] [| 0xFCuy; 0x0Buy |]
              codeBody [] [| 0xFCuy; 0x20uy |]
              codeBody [] (cat [ opI32Const 0; opI32Const 0; opMemCopy 0uy 0uy ]) ]
            []
    check "w17-bulk-edge-traps" (
        (match runModule h noMemBulk "cpy_nomem" [||] 100 1 with Err Inval -> true | _ -> false)
        && (match runModule h noMemBulk "fill_nomem" [||] 100 1 with Err Inval -> true | _ -> false)
        && (match runModule h noMemBulk "cpy_trunc" [||] 100 1 with Err Inval -> true | _ -> false)
        && (match runModule h noMemBulk "fill_trunc" [||] 100 1 with Err Inval -> true | _ -> false)
        && (match runModule h noMemBulk "fc_unknown" [||] 100 1 with Err NoSys -> true | _ -> false)
        && (match runModule h noMemBulk "cpy_underflow" [||] 100 1 with Err Inval -> true | _ -> false))

    // --- B. Table (sec 4), Elem (sec 9), DataCount (sec 12), call_indirect (0x11) ---
    let stdoutSink = createCaptureSink 128
    let hOut = createHost { emptyCapabilities with Stdout = Some stdoutSink }
    let tableWasm =
        buildFullWasm
            [ // 0: (i32, i32) -> i32
              funcType [ i32t; i32t ] [ i32t ]
              // 1: (i32, i32, i64) -> i64
              funcType [ i32t; i32t; i64t ] [ i64t ]
              // 2: (i32) -> i32 (recursive fact)
              funcType [ i32t ] [ i32t ]
              // 3: (i32) -> () (void writer)
              funcType [ i32t ] []
              // 4: () -> i32 (mismatch check)
              funcType [] [ i32t ]
              // 5: (i32, i32) -> i32  <-- typeIdx 5 == 0x05!
              funcType [ i32t; i32t ] [ i32t ]
              // 6: (i32, i32) -> i32 (entry for dispatch)
              funcType [ i32t; i32t ] [ i32t ]
              // 7: (i32, i32, i32) -> i32
              funcType [ i32t; i32t; i32t ] [ i32t ]
              // 8: (i32, i32, i64, i32) -> i64
              funcType [ i32t; i32t; i64t; i32t ] [ i64t ]
              // 9: (i32, i32) -> i32 (host stdout.write)
              funcType [ i32t; i32t ] [ i32t ]
              // 10: (i32) -> i64 (wrong return type check)
              funcType [ i32t ] [ i64t ]
              // 11: (i32, i32) -> i32  <-- typeIdx 11 == 0x0B!
              funcType [ i32t; i32t ] [ i32t ]
              // 12: (i32, i32, i32) -> i32 (if/else skipping 0x05/0x0B immediates)
              funcType [ i32t; i32t; i32t ] [ i32t ] ]
            [ impFunc "wasi:cli/stdout" "write" 9 ] // func 0 = imported stdout.write
            [ 0; 0; 1; 2; 3; 7; 8; 2; 2; 2; 12; 12; 0; 7; 0 ]
            // table of size 10, max 50000 (clamped to maxTableSize)
            (tableSec 10u (Some 50000u))
            1 1
            [ expFunc "dispatch2" 6       // (a, b, idx) -> call_indirect type 0
              expFunc "dispatch3" 7       // (a, b, c:i64, idx) -> call_indirect type 1
              expFunc "fact" 8            // (n) -> call_indirect slot 3 recursively
              expFunc "deep_rec" 9        // (n) -> triggers call-depth Overflow
              expFunc "call_void" 10      // (v) -> call_indirect slot 4 void
              expFunc "test_05_0b" 11     // (sel, a, b) -> uses typeIdx 5 (0x05) & 11 (0x0B) inside if/else
              expFunc "skip_05_0b" 12     // (sel, a, b) -> untaken branch has call_indirect 0x05 0x0B
              expFunc "bad_table_idx" 13  // calls tableIdx=1 -> Inval
              expFunc "bad_type_idx" 14   // calls typeIdx=99 -> Inval
              expFunc "call_host_ind" 15 ] // (ptr, len) -> call_indirect imported stdout.write (slot 7)
            [ // slot 0 = func 2 (overwritten below to func 1!), slot 1 = func 2, slot 2 = func 3, slot 3 = func 4, slot 4 = func 5
              elemSeg 0 [ 2u; 2u; 3u; 4u; 5u ]
              // overlapping overwrite: slot 0 := func 1 (add)
              elemSeg 0 [ 1u ]
              // slot 5 = null, slot 6 = null, slot 7 = func 0 (imported stdout.write)
              elemSeg 7 [ 0u ]
              // empty segment at exact boundary (off = 10, count = 0)
              elemSeg 10 [] ]
            (sec 12uy (lebU32 1u))
            [ // func 1: add(a, b)
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opI32Add ])
              // func 2: sub(a, b)
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opI32Sub ])
              // func 3: multi(a:i32, b:i32, c:i64) -> (a - b) + c
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opI32Sub; opExtendI32U; opLocalGet 2; opI64Add ])
              // func 4: fact(n) via indirect self-call on slot 3
              codeBody [] (cat [
                  opLocalGet 0; opI32Const 1; opI32LeS
                  opIf i32t
                  opI32Const 1
                  opElse
                  opLocalGet 0
                  opLocalGet 0; opI32Const 1; opI32Sub; opI32Const 3; opCallIndirect 2u 0u
                  opI32Mul
                  opEnd ])
              // func 5: void_store(v) writes byte v to mem[50]
              codeBody [] (cat [ opI32Const 50; opLocalGet 0; opI32Store8 0 ])
              // func 6: dispatch2(a, b, idx)
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opLocalGet 2; opCallIndirect 0u 0u ])
              // func 7: dispatch3(a, b, c, idx)
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opLocalGet 2; opLocalGet 3; opCallIndirect 1u 0u ])
              // func 8: call fact via slot 3
              codeBody [] (cat [ opLocalGet 0; opI32Const 3; opCallIndirect 2u 0u ])
              // func 9: deep_rec(n) -> calls slot 3 (triggers Overflow at maxCallDepth=32)
              codeBody [] (cat [ opLocalGet 0; opI32Const 3; opCallIndirect 2u 0u ])
              // func 10: call_void(v) -> call_indirect slot 4 then return 42
              codeBody [] (cat [ opLocalGet 0; opI32Const 4; opCallIndirect 3u 0u; opI32Const 42 ])
              // func 11: test_05_0b(sel, a, b) -> if sel call_indirect(type=5, table=0) else call_indirect(type=11, table=0)
              codeBody [] (cat [
                  opLocalGet 0
                  opIf i32t
                  opLocalGet 1; opLocalGet 2; opI32Const 0; opCallIndirect 5u 0u
                  opElse
                  opLocalGet 1; opLocalGet 2; opI32Const 1; opCallIndirect 11u 0u
                  opEnd ])
              // func 12: skip_05_0b(sel, a, b) -> untaken branch has call_indirect 0x05 0x0B!
              codeBody [] (cat [
                  opLocalGet 0
                  opIf i32t
                  opLocalGet 1; opLocalGet 2; opI32Const 0; opCallIndirect 5u 11u
                  opElse
                  opI32Const 88
                  opEnd ])
              // func 13: bad tableIdx=1
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opI32Const 0; opCallIndirect 0u 1u ])
              // func 14: bad typeIdx=99
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opI32Const 0; opCallIndirect 99u 0u ])
              // func 15: call imported stdout.write via slot 7
              codeBody [] (cat [ opLocalGet 0; opLocalGet 1; opI32Const 7; opCallIndirect 9u 0u ]) ]
            [ dataSeg 0 (System.Text.Encoding.ASCII.GetBytes("hi!")) ]

    match instantiateModule hOut tableWasm 1 with
    | Err e -> check (sprintf "w17-table-inst (%A)" e) false
    | Ok inst ->
        let mem = instanceMemory inst
        // Overlapping elem segment + dispatch
        check "w17-call-indirect-dispatch-overlap" (
            (match callInstanceFunc inst "dispatch2" [| 10L; 3L; 0L |] 1000 with Ok r -> r.ReturnValue = 13L | _ -> false)
            && (match callInstanceFunc inst "dispatch2" [| 10L; 3L; 1L |] 1000 with Ok r -> r.ReturnValue = 7L | _ -> false))
        // Multi-arg + i64 result (checks exact stack arg order)
        check "w17-call-indirect-multi-arg-result" (
            match callInstanceFunc inst "dispatch3" [| 15L; 5L; 10000000000L; 2L |] 1000 with
            | Ok r -> r.ReturnValue = 10000000010L
            | Err _ -> false)
        // Void indirect call
        check "w17-call-indirect-void" (
            match callInstanceFunc inst "call_void" [| 0x77L |] 1000 with
            | Ok r -> r.ReturnValue = 42L && mem.[50] = 0x77uy
            | Err _ -> false)
        // Recursive call_indirect via iterative call stack + maxCallDepth overflow
        check "w17-call-indirect-recursive" (
            (match callInstanceFunc inst "fact" [| 6L |] 10000 with Ok r -> r.ReturnValue = 720L | _ -> false)
            && (match callInstanceFunc inst "deep_rec" [| 40L |] 100000 with Err Overflow -> true | _ -> false))
        // Imported host function dispatched via call_indirect
        check "w17-call-indirect-host-import" (
            match callInstanceFunc inst "call_host_ind" [| 0L; 3L |] 1000 with
            | Ok r -> r.ReturnValue = 3L && System.Text.Encoding.ASCII.GetString(stdoutSink.ReadCaptured()) = "hi!"
            | Err _ -> false)
        // Null slot -> Err Inval
        check "w17-call-indirect-null-slot" (
            (match callInstanceFunc inst "dispatch2" [| 1L; 2L; 5L |] 1000 with Err Inval -> true | _ -> false)
            && (match callInstanceFunc inst "dispatch2" [| 1L; 2L; 6L |] 1000 with Err Inval -> true | _ -> false))
        // OOB index (exact len, > len, negative/-1) -> Err Fault
        check "w17-call-indirect-oob" (
            (match callInstanceFunc inst "dispatch2" [| 1L; 2L; 10L |] 1000 with Err Fault -> true | _ -> false)
            && (match callInstanceFunc inst "dispatch2" [| 1L; 2L; 999L |] 1000 with Err Fault -> true | _ -> false)
            && (match callInstanceFunc inst "dispatch2" [| 1L; 2L; -1L |] 1000 with Err Fault -> true | _ -> false))
        // Signature mismatch (wrong param count/type, wrong result count/type) -> Err Inval
        check "w17-call-indirect-sig-mismatch" (
            (match callInstanceFunc inst "dispatch2" [| 1L; 2L; 2L |] 1000 with Err Inval -> true | _ -> false)
            && (match callInstanceFunc inst "dispatch2" [| 1L; 2L; 3L |] 1000 with Err Inval -> true | _ -> false)
            && (match callInstanceFunc inst "dispatch2" [| 1L; 2L; 4L |] 1000 with Err Inval -> true | _ -> false)
            && (match callInstanceFunc inst "dispatch3" [| 1L; 2L; 3L; 0L |] 1000 with Err Inval -> true | _ -> false))
        // Invalid tableIdx / typeIdx -> Err Inval
        check "w17-call-indirect-bad-immediates" (
            (match callInstanceFunc inst "bad_table_idx" [| 1L; 2L |] 1000 with Err Inval -> true | _ -> false)
            && (match callInstanceFunc inst "bad_type_idx" [| 1L; 2L |] 1000 with Err Inval -> true | _ -> false))
        // 0x05 and 0x0B bytes inside call_indirect immediates (both executed and skipped)
        check "w17-call-indirect-05-0b-immediates" (
            (match callInstanceFunc inst "test_05_0b" [| 1L; 20L; 5L |] 1000 with Ok r -> r.ReturnValue = 25L | _ -> false)
            && (match callInstanceFunc inst "test_05_0b" [| 0L; 20L; 5L |] 1000 with Ok r -> r.ReturnValue = 15L | _ -> false)
            && (match callInstanceFunc inst "skip_05_0b" [| 0L; 1L; 2L |] 1000 with Ok r -> r.ReturnValue = 88L | _ -> false)
            && (match callInstanceFunc inst "skip_05_0b" [| 1L; 1L; 2L |] 1000 with Err Inval -> true | _ -> false))

    // Table, Elem & DataCount parse rejections
    let expectInstErr (name: string) (expected: WasiErrno) (wasm: byte[]) =
        check name (match instantiateModule h wasm 1 with Err e when e = expected -> true | _ -> false)

    // Table rejections
    expectInstErr "w17-table-count-0-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (sec 4uy (vec [])) 0 0 [ expFunc "f" 0 ] [] [||] [ codeBody [] [||] ] [])
    expectInstErr "w17-table-count-2-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (sec 4uy (vec [ [| 0x70uy; 0x00uy; 0x01uy |]; [| 0x70uy; 0x00uy; 0x01uy |] ])) 0 0 [ expFunc "f" 0 ] [] [||] [ codeBody [] [||] ] [])
    expectInstErr "w17-table-non-funcref-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (sec 4uy (vec [ [| 0x6Fuy; 0x00uy; 0x01uy |] ])) 0 0 [ expFunc "f" 0 ] [] [||] [ codeBody [] [||] ] [])
    expectInstErr "w17-table-bad-flags-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (sec 4uy (vec [ [| 0x70uy; 0x02uy; 0x01uy |] ])) 0 0 [ expFunc "f" 0 ] [] [||] [ codeBody [] [||] ] [])
    expectInstErr "w17-table-min-over-cap-rejected" NoSpc
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (tableSec 1025u None) 0 0 [ expFunc "f" 0 ] [] [||] [ codeBody [] [||] ] [])
    expectInstErr "w17-table-max-lt-min-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (tableSec 4u (Some 2u)) 0 0 [ expFunc "f" 0 ] [] [||] [ codeBody [] [||] ] [])
    expectInstErr "w17-table-trailing-bytes-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (sec 4uy (cat [ vec [ [| 0x70uy; 0x00uy; 0x01uy |] ]; [| 0x99uy |] ])) 0 0 [ expFunc "f" 0 ] [] [||] [ codeBody [] [||] ] [])
    // Max u32::MAX must clamp cleanly instead of wrapping to -1
    check "w17-table-max-u32max-clamped" (
        let w = buildFullWasm [ funcType [] [] ] [] [ 0 ] (tableSec 2u (Some 0xFFFFFFFFu)) 0 0 [ expFunc "f" 0 ] [] [||] [ codeBody [] [||] ] []
        match instantiateModule h w 1 with Ok _ -> true | _ -> false)

    // Elem rejections
    expectInstErr "w17-elem-no-table-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] [||] 0 0 [ expFunc "f" 0 ] [ elemSeg 0 [ 0u ] ] [||] [ codeBody [] [||] ] [])
    expectInstErr "w17-elem-bad-tag-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (tableSec 2u None) 0 0 [ expFunc "f" 0 ] [ cat [ [| 0x01uy; 0x00uy |]; vec [ lebU32 0u ] ] ] [||] [ codeBody [] [||] ] [])
    expectInstErr "w17-elem-i64-offset-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (tableSec 2u None) 0 0 [ expFunc "f" 0 ] [ cat [ [| 0x00uy |]; opI64Const 0L; [| 0x0Buy |]; vec [ lebU32 0u ] ] ] [||] [ codeBody [] [||] ] [])
    expectInstErr "w17-elem-neg-offset-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (tableSec 2u None) 0 0 [ expFunc "f" 0 ] [ elemSeg -1 [ 0u ] ] [||] [ codeBody [] [||] ] [])
    expectInstErr "w17-elem-oob-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (tableSec 2u None) 0 0 [ expFunc "f" 0 ] [ elemSeg 1 [ 0u; 0u ] ] [||] [ codeBody [] [||] ] [])
    expectInstErr "w17-elem-empty-past-end-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (tableSec 2u None) 0 0 [ expFunc "f" 0 ] [ elemSeg 3 [] ] [||] [ codeBody [] [||] ] [])
    expectInstErr "w17-elem-bad-funcidx-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (tableSec 2u None) 0 0 [ expFunc "f" 0 ] [ elemSeg 0 [ 1u ] ] [||] [ codeBody [] [||] ] [])
    expectInstErr "w17-elem-u32max-funcidx-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (tableSec 2u None) 0 0 [ expFunc "f" 0 ] [ elemSeg 0 [ 0xFFFFFFFFu ] ] [||] [ codeBody [] [||] ] [])
    expectInstErr "w17-elem-trailing-bytes-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] (tableSec 2u None) 0 0 [ expFunc "f" 0 ] [ cat [ elemSeg 0 [ 0u ]; [| 0xAAuy |] ] ] [||] [ codeBody [] [||] ] [])

    // call_indirect without table & stack underflow
    let noTableIndirect =
        buildFullWasm [ funcType [] [] ] [] [ 0 ] [||] 0 0 [ expFunc "f" 0 ] [] [||]
            [ codeBody [] (cat [ opI32Const 0; opCallIndirect 0u 0u ]) ] []
    expectInstErr "w17-datacount-mismatch-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] [||] 1 1 [ expFunc "f" 0 ] [] (sec 12uy (lebU32 2u)) [ codeBody [] [||] ] [ dataSeg 0 [| 1uy |] ])
    expectInstErr "w17-datacount-trailing-rejected" Inval
        (buildFullWasm [ funcType [] [] ] [] [ 0 ] [||] 0 0 [ expFunc "f" 0 ] [] (sec 12uy (cat [ lebU32 0u; [| 0x55uy |] ])) [ codeBody [] [||] ] [])
    check "w17-datacount-0-empty-ok" (
        let w = buildFullWasm [ funcType [] [] ] [] [ 0 ] [||] 0 0 [ expFunc "f" 0 ] [] (sec 12uy (lebU32 0u)) [ codeBody [] [||] ] []
        match instantiateModule h w 1 with Ok _ -> true | _ -> false)
    check "w17-call-indirect-no-table-traps" (
        match runModule h noTableIndirect "f" [||] 100 1 with Err Inval -> true | _ -> false)
    let underflowIndirect =
        buildFullWasm [ funcType [] [] ] [] [ 0 ] (tableSec 1u None) 0 0 [ expFunc "f" 0 ] [ elemSeg 0 [ 0u ] ] [||]
            [ codeBody [] (opCallIndirect 0u 0u) ] []
    check "w17-call-indirect-underflow-traps" (
        match runModule h underflowIndirect "f" [||] 100 1 with Err Inval -> true | _ -> false)

// ============================================================================
// 32. Built-in bootProbe ()
// ============================================================================

let testBootProbe () =
    check "boot-probe-pass" (bootProbe () = 1)

// Run all tests
testCli ()
testClocksAndRng ()
testFilesystem ()
testVfsScopeBridge ()
testSockets ()
testStaleHandles ()
testCustomCaps ()
testPreview1 ()
testFailClosed ()
testRbtWasmAdapters ()
testComponentParser ()
testCanonicalAbi ()
testIoPollAndStreams ()
testMultiModuleComponentLinking ()
testCanonicalAbiWave2 ()
testNestedComponentExecution ()
testCanonicalAbiWave3 ()
testTypedCanonLiftLowerMarshaling ()
testWave4ClocksAndRngGating ()
testWave4CanonResources ()
testWave5Floats ()
testWave5OwnBorrow ()
testWave6 ()
testWave7 ()
testWave8 ()
testWave9 ()
testWave10 ()
testWave11 ()
testWave12 ()
testWave13 ()
testWave14 ()
testWave15 ()
testWave16 ()
testWave17 ()
testBootProbe ()

printfn "WASI Preview 2 tests: %d passed, %d failed" passed failed
if failed > 0 then exit 1
