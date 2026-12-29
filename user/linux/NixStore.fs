module NixStore

// Only System Linux receives these assets. Resolve the package once at
// composition, never inside a VMM or on a guest-initiated virtio-fs reset.
let tag = "nixstore"
let private name = "rbt-demo"
let private ascii (s: string) = Array.init s.Length (fun i -> byte (int s.[i]))

let private bind f value =
    match value with
    | Packages.Ok x -> f x
    | Packages.Err e -> Packages.Err e

let private stage store =
    Packages.beginStage store name "1.0.0" Packages.UntrustedArtifact [||] [||]
    |> bind (fun st ->
        Packages.addAsset st "hello.txt" (ascii "Hello from rbt-os Packages/1 nixstore closure!\n")
        |> bind (fun () -> Packages.addAsset st "manifest.txt" (ascii "package=rbt-demo\nversion=1.0.0\nmode=ro\ntag=nixstore\n"))
        |> bind (fun () -> Packages.commitStage st))
    |> bind (fun pkg -> Packages.bindProfile store "linux-nixstore" [|pkg|])
    |> bind (fun _ -> Packages.delegateClosure store "linux-nixstore")
    |> bind (fun grant -> Packages.resolve grant name)

let exportClosure () =
    match Packages.createStore (BlockLease.createRamBackend 64) 16 |> bind stage with
    | Packages.Err _ -> None
    | Packages.Ok view ->
        match Packages.openAsset view "hello.txt", Packages.openAsset view "manifest.txt" with
        | Packages.Ok hello, Packages.Ok manifest ->
            Some [| name + "/hello.txt", hello
                    name + "/manifest.txt", manifest
                    "0core0001rbt00000000000000000000-coreutils-9.5/README", ascii "rbt-os core-cli closure (read-only virtiofs)\n" |]
        | _ -> None
