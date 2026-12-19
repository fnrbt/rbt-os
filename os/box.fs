module Box

open CapRpc

// The scalar native ABI is just one adapter, not the IPC protocol.
type Port = int64 -> int64 option

let local image : Port = fun word -> boxCall image word

let connect (first: Port) (second: Port) : Port =
    fun word ->
        match first word with
        | Some value -> second value
        | None -> None

let export interfaceName methodName (port: Port) =
    service interfaceName [|
        methodOf 2 methodName wordKind wordKind (fun arg ->
            match arg with
            | Word n ->
                match port n with Some v -> Word v | None -> Error closed
            | _ -> Error badType)
    |]

let bind target name : Port option =
    match lookup target name with
    | Some s when s.Input = wordKind && s.Output = wordKind ->
        Some (fun word ->
            match invoke target s.Id (Word word) with Word v -> Some v | _ -> None)
    | _ -> None

// Registry entries are chosen by the composer, not looked up by the OS.
// Loading lends the registry's image to the transport, which grants the
// caller its own reference. Opening can return a wrapper or a direct route.
type Library = { Name: string; Image: BoxImage; Interface: string; Method: string }

let instance lib = export lib.Interface lib.Method (local lib.Image)

let private serveLibrary (channel, lib) =
    if boxTake lib.Image then serve channel (instance lib)

let launch lib =
    match spawn "library" 0 (heapSize 524288L<bytes>) 65536L<bytes>
              (fun child -> if boxShare lib.Image child then Some lib else None)
              (boxReclaim lib.Image) serveLibrary with
    | Some worker -> handoff worker
    | None -> Error exhausted

// Managed entries are factories, not code grants. Their runtime owns
// allocation, roots and dispatch. A caller cannot load their entry address.
type Module =
    | Scalar of Library
    | Managed of string * (unit -> Value)

let private moduleName entry =
    match entry with Scalar lib -> lib.Name | Managed (name, _) -> name

let registry (libraries: Module[]) =
    let find action arg =
        match arg with
        | Text name ->
            let mutable i = 0
            while i < libraries.Length && moduleName libraries.[i] <> name do i <- i + 1
            if i = libraries.Length then Error unknown else action libraries.[i]
        | _ -> Error badType
    let load entry =
        match entry with Scalar lib -> Image lib.Image | Managed _ -> Error denied
    let activate entry =
        match entry with Scalar lib -> launch lib | Managed (_, create) -> create ()
    service "Modules/1" [|
        methodOf 2 "load" textKind moduleKind (find load)
        methodOf 3 "open" textKind objectKind (find activate)
    |]
