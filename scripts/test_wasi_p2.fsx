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
              funcType [ i64t; i32t; i32t ] [ i64t ]
              funcType [ i64t ] [ i64t ]
              funcType [] [ i64t ] ]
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
              funcType [ i64t; i32t; i32t ] [ i64t ]
              funcType [ i64t ] [ i64t ]
              funcType [] [ i64t ] ]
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
            [ funcType [ i32t; i32t ] [ i64t ]
              funcType [ i32t; i32t; i32t; i32t ] [ i64t ]
              funcType [] [ i64t ] ]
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
// 11. Built-in bootProbe ()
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
testBootProbe ()

printfn "WASI Preview 2 tests: %d passed, %d failed" passed failed
if failed > 0 then exit 1
