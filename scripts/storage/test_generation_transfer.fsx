// Host proof of what an OS update downloads: the exact GETs and body bytes that
// PackageRelease.retainGeneration causes over real loopback HTTP, and that a failed
// transfer leaves the retained generation intact (needs OpenSSL 3).
// dotnet fsi --define:RBO_HOST --define:VFS_SCOPE_HOST --define:HOST_TEST scripts/storage/test_generation_transfer.fsx [--cli PACKAGE_RELEASE_DLL] [INPUT_DIR]
//
// Releases come from the real CLI with throwaway keys. Without --cli it is built here,
// outside the checkout. The store is a sparse 512 MiB file that is closed and mounted
// again between any transfer and the check of its result. Everything written lives in
// one private temporary directory.
//
// Without INPUT_DIR the payload is a small generated one. INPUT_DIR is only read, and
// must hold BOOTX64.EFI, pkg-notes.rbo, Composit.rbo, init.rbu, desktop.elf,
// fonts.rbtf, editor.rbo, write.rbo, write-final.rbo and
// art/{prism,sumi,solstice}.rbta.
#load "../../os/rbo.fs"
#load "../../os/managed_link.fs"
#load "../../lib/storage/VfsScope.fs"
#load "../../services/storage/block_lease.fs"
#load "../../services/storage/block_pool.fs"
#load "../../user/packages/packages.fs"
#load "../../user/packages/package_release.fs"

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks

[<Literal>]
let Target = "desktop-dev"

[<Literal>]
let Key = "os-generation"

[<Literal>]
let ImageBytes = 536870912L // sparse

[<Literal>]
let ImageMaxPackages = 1024

let chunkBytes = PackageRelease.BootChunkBytes

let require ok reason = if not ok then failwith reason
let some what = function Some x -> x | None -> failwithf "%s failed" what
let package what = function Packages.Ok x -> x | Packages.Err e -> failwithf "%s: %A" what e

let cliOption, inputOption =
    let rec parse (cli: string option) (input: string option) (args: string list) =
        match args with
        | [] -> cli, input
        | "--" :: rest -> parse cli input rest
        | "--cli" :: path :: rest when cli.IsNone -> parse (Some (Path.GetFullPath path)) input rest
        | dir :: rest when input.IsNone && dir <> "" && dir.[0] <> '-' -> parse cli (Some (Path.GetFullPath dir)) rest
        | _ ->
            eprintfn "Usage: test_generation_transfer.fsx [--cli PACKAGE_RELEASE_DLL] [INPUT_DIR]"
            exit 2
    parse None None (List.tail (List.ofArray fsi.CommandLineArgs))

let repo = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", ".."))
let temp = Directory.CreateTempSubdirectory("rbt-generation-transfer-").FullName
let inTemp (name: string) = Path.Combine(temp, name)

let createNew (path: string) (bytes: byte[]) =
    use file = new FileStream(path, FileMode.CreateNew, FileAccess.Write)
    file.Write(bytes, 0, bytes.Length)

let sameBytes (a: byte[]) (b: byte[]) =
    MemoryExtensions.SequenceEqual(ReadOnlySpan<byte>(a), ReadOnlySpan<byte>(b))

let flipAt (at: int) (bytes: byte[]) : byte[] =
    let changed = Array.copy bytes
    changed.[at] <- changed.[at] ^^^ 1uy
    changed

let flipLast (bytes: byte[]) = flipAt (bytes.Length - 1) bytes

// ---- Processes and keys -----------------------------------------------------

let execute (program: string) (args: string list) : int * string * string =
    let info =
        ProcessStartInfo(
            program,
            UseShellExecute = false,
            WorkingDirectory = repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true)
    for arg in args do info.ArgumentList.Add arg
    use child = Process.Start info
    let output = child.StandardOutput.ReadToEndAsync()
    let error = child.StandardError.ReadToEnd()
    child.WaitForExit()
    child.ExitCode, output.Result, error

let succeed program args : string =
    let code, output, error = execute program args
    if code <> 0 then failwithf "%s %s: exit %d\n%s%s" program (List.head args) code output error
    output

/// Build the CLI outside the checkout, so that a stale build there is never used.
let buildCli () : string =
    let host = inTemp "host"
    succeed "dotnet" [ "build"; "tools/package-release/package-release.fsproj"; "--artifacts-path"; inTemp "build"
                       "-o"; host; "--nologo"; "-v:q"; "-m:1"; "--disable-build-servers" ] |> ignore
    Path.Combine(host, "package-release.dll")

/// Create an Ed25519 key pair; returns the private and public PEM paths.
let createKey (name: string) : string * string =
    let privatePem, publicPem = inTemp (name + ".pem"), inTemp (name + ".pub.pem")
    succeed "openssl" [ "genpkey"; "-algorithm"; "ed25519"; "-out"; privatePem ] |> ignore
    succeed "openssl" [ "pkey"; "-in"; privatePem; "-pubout"; "-out"; publicPem ] |> ignore
    privatePem, publicPem

let verifyWith (publicPem: string) (message: byte[]) (signature: byte[]) : bool =
    let messagePath, signaturePath = inTemp "verify.message", inTemp "verify.signature"
    File.WriteAllBytes(messagePath, message)
    File.WriteAllBytes(signaturePath, signature)
    let code, _, _ =
        execute "openssl" [ "pkeyutl"; "-verify"; "-rawin"; "-pubin"; "-inkey"; publicPem
                            "-in"; messagePath; "-sigfile"; signaturePath ]
    code = 0

let signWith (privatePem: string) (message: byte[]) : byte[] =
    let messagePath, signaturePath = inTemp "sign.message", inTemp "sign.signature"
    File.WriteAllBytes(messagePath, message)
    succeed "openssl" [ "pkeyutl"; "-sign"; "-rawin"; "-inkey"; privatePem; "-in"; messagePath; "-out"; signaturePath ]
    |> ignore
    File.ReadAllBytes signaturePath

// ---- Payload ----------------------------------------------------------------

/// The inputs of every release. Options publish all packages but pkg-write, and
/// Assets lists those packages as name, asset and file.
type Source =
    { Efi: string
      Options: string list
      Assets: (string * string * string) list
      Write: string
      WriteFinal: string }

let appOption (id: string) (window: string) (path: string) = [ "--app"; $"{id}:{window}:{path}" ]

let realSource (dir: string) : Source =
    let file (name: string) =
        let path = Path.Combine(dir, name)
        require (File.Exists path) $"missing input: {path}"
        path
    let notes, compositor, userspace = file "pkg-notes.rbo", file "Composit.rbo", file "init.rbu"
    let worker, fonts, editor = file "desktop.elf", file "fonts.rbtf", file "editor.rbo"
    let art = [ for name in [ "prism"; "sumi"; "solstice" ] -> "rbt-art-" + name, name + ".rbta", file $"art/{name}.rbta" ]
    { Efi = file "BOOTX64.EFI"
      Options =
        [ "--notes-rbo"; notes; "--userspace"; userspace; "--compositor"; compositor; "--gpu-worker"; worker
          "--desktop-fonts"; fonts; "--desktop-art"; Path.Combine(dir, "art") ]
        @ appOption "pkg-editor" "Editor:960:620:mono" editor
      Assets =
        [ "pkg-notes", "app.rbo", notes
          "rbt-init", "init.rbu", userspace
          "rbt-compositor", "Composit.rbo", compositor
          "rbt-gpu-worker", "worker.elf", worker
          "rbt-fonts", "fonts.rbtf", fonts
          "pkg-editor", "app.rbo", editor ] @ art
      Write = file "write.rbo"
      WriteFinal = file "write-final.rbo" }

/// Three small apps and an EFI image of two chunks and a short tail, all different.
let generatedSource () : Source =
    let dir = Directory.CreateDirectory(inTemp "input").FullName
    let pattern length seed =
        Array.init length (fun i -> byte (i * 31 + (i >>> 8) * 17 + (i >>> 16) * 5 + seed))
    let file (name: string) (bytes: byte[]) =
        let path = Path.Combine(dir, name)
        createNew path bytes
        path
    /// RBP1: guest, stubs and runtime lengths, then those segments.
    let app (name: string) (guest: int) (seed: int) =
        let words = [ guest; 300; 700 ] |> List.map (fun n -> Array.init 4 (fun i -> byte (n >>> (8 * i)))) |> Array.concat
        file name (Array.concat [ "RBP1"B; words; pattern (guest + 1000) seed ])
    let notes, editor = app "pkg-notes.rbo" 5000 1, app "editor.rbo" 9000 2
    { Efi = file "BOOTX64.EFI" (pattern (2 * chunkBytes + 5000) 5)
      Options = [ "--notes-rbo"; notes ] @ appOption "pkg-editor" "Editor:960:620:mono" editor
      Assets = [ "pkg-notes", "app.rbo", notes; "pkg-editor", "app.rbo", editor ]
      Write = app "write.rbo" 7000 3
      WriteFinal = app "write-final.rbo" 7000 4 }

// ---- EFI images -------------------------------------------------------------

let fileLength (path: string) : int = int (FileInfo path).Length
let chunkCount (length: int) = (length + chunkBytes - 1) / chunkBytes
let chunkSize (length: int) (index: int) = min chunkBytes (length - index * chunkBytes)

let readAt (path: string) (at: int64) (count: int) : byte[] =
    use file = File.OpenRead path
    file.Position <- at
    let bytes = Array.zeroCreate<byte> count
    file.ReadExactly(bytes, 0, count)
    bytes

/// Copy an image with the byte at `at` changed to another, nonzero value.
let copyWithChange (source: string) (path: string) (at: int64) =
    let before = (readAt source at 1).[0]
    use input = File.OpenRead source
    use output = new FileStream(path, FileMode.CreateNew, FileAccess.Write)
    input.CopyTo output
    output.Position <- at
    output.WriteByte(if before = 0xA5uy then 0x5Auy else before ^^^ 0xA5uy)

/// Write the chunks of `source` with these indexes, one at a time.
let assembleChunks (source: string) (path: string) (order: int list) =
    let length = fileLength source
    use input = File.OpenRead source
    use output = new FileStream(path, FileMode.CreateNew, FileAccess.Write)
    let buffer = Array.zeroCreate<byte> chunkBytes
    for index in order do
        let size = chunkSize length index
        input.Position <- int64 index * int64 chunkBytes
        input.ReadExactly(buffer, 0, size)
        output.Write(buffer, 0, size)

// ---- Loopback server --------------------------------------------------------

/// What the server offers: the files of a release directory, some of them replaced.
type Site = { Dir: string; Replaced: Map<string, byte[]> }

/// One answered request and the body bytes written to its socket.
type Served = { Path: string; Status: int; Body: int64 }

type Server =
    { Port: int
      Offer: Site -> unit
      /// Everything served since the last call, once every connection is finished.
      Take: unit -> Served list
      Stop: unit -> unit }

/// The request up to and including the empty line, or None if none was sent.
let readHead (stream: Stream) : string option =
    let head = StringBuilder()
    let mutable ended = false
    while not ended do
        let value = stream.ReadByte()
        if value < 0 then ended <- true
        else
            head.Append(char value) |> ignore
            require (head.Length <= 8192) "request head is too long"
            ended <- head.Length >= 4 && head.ToString(head.Length - 4, 4) = "\r\n\r\n"
    if head.Length = 0 then None else Some (head.ToString())

/// Plain names separated by '/', which cannot leave a directory.
let isPlainPath (path: string) : bool =
    path.Split('/')
    |> Array.forall (fun part ->
        part <> "" && part <> "." && part <> ".."
        && part |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '.' || c = '-' || c = '_'))

/// Answer the one request of a connection.
let answer (site: Site) (client: TcpClient) (record: Served -> unit) : unit =
    use client = client
    client.ReceiveTimeout <- 60000
    client.SendTimeout <- 60000
    use stream = client.GetStream()
    match readHead stream with
    | None -> ()
    | Some head ->
        let path =
            match head.Split("\r\n").[0].Split(' ') with
            | [| "GET"; target; "HTTP/1.1" |] when target.Length > 1 && target.[0] = '/' -> target.Substring 1
            | _ -> failwithf "unexpected request: %s" head
        let sendHead (status: string) (length: int64) =
            let text = $"HTTP/1.1 {status}\r\nContent-Length: {length}\r\nConnection: close\r\n\r\n"
            let bytes = Encoding.ASCII.GetBytes text
            stream.Write(bytes, 0, bytes.Length)
        let source : Stream option =
            match site.Replaced.TryFind path with
            | Some bytes -> Some (new MemoryStream(bytes) :> Stream)
            | None ->
                let file = Path.Combine(site.Dir, path)
                if isPlainPath path && File.Exists file then Some (File.OpenRead file :> Stream) else None
        match source with
        | None ->
            sendHead "404 Not Found" 0L
            record { Path = path; Status = 404; Body = 0L }
        | Some body ->
            use body = body
            sendHead "200 OK" body.Length
            let buffer = Array.zeroCreate<byte> 65536
            let mutable sent = 0L
            let mutable count = body.Read(buffer, 0, buffer.Length)
            while count > 0 do
                stream.Write(buffer, 0, count)
                sent <- sent + int64 count
                count <- body.Read(buffer, 0, buffer.Length)
            record { Path = path; Status = 200; Body = sent }

let startServer () : Server =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    listener.Start()
    let gate = obj ()
    let served = ResizeArray<Served>()
    let handlers = ResizeArray<Task>()
    let site = ref { Dir = ""; Replaced = Map.empty }
    let stopped = ref false
    let record (entry: Served) = lock gate (fun () -> served.Add entry)
    let accept () =
        try
            while true do
                let client = listener.AcceptTcpClient()
                // Registered under the lock, so Take sees every connection that a
                // finished request used.
                lock gate (fun () ->
                    let offered = site.Value
                    handlers.Add(Task.Run(Action(fun () -> answer offered client record))))
        with error -> if not (lock gate (fun () -> stopped.Value)) then eprintfn "server: %s" error.Message
    let thread = Thread(ThreadStart accept, IsBackground = true)
    thread.Start()
    { Port = (listener.LocalEndpoint :?> IPEndPoint).Port
      Offer = fun next -> lock gate (fun () -> site.Value <- next)
      Take = fun () ->
          let pending : Task[] = lock gate (fun () -> handlers.ToArray())
          Task.WaitAll pending
          lock gate (fun () ->
              let entries = List.ofSeq served
              served.Clear()
              handlers.Clear()
              entries)
      Stop = fun () ->
          lock gate (fun () -> stopped.Value <- true)
          listener.Stop() }

// ---- Client -----------------------------------------------------------------

/// One use of the fetch callback: the limit it was given and the body bytes read.
type Call = { Name: string; Limit: int; Received: int64 }

let calls = ResizeArray<Call>()

/// GET one release file, reading at most `limit` bytes.
let fetchFrom (http: HttpClient) (port: int) (path: string) (limit: int) : byte[] option =
    let mutable received = 0L
    let result =
        try
            use request = new HttpRequestMessage(HttpMethod.Get, Uri($"http://127.0.0.1:{port}/{path}"))
            use response = http.Send(request, HttpCompletionOption.ResponseHeadersRead)
            let length = response.Content.Headers.ContentLength
            if response.StatusCode <> HttpStatusCode.OK || not length.HasValue || length.Value > int64 limit then
                eprintfn "GET %s: status %d, limit %d" path (int response.StatusCode) limit
                None
            else
                use body = response.Content.ReadAsStream()
                let bytes = Array.zeroCreate<byte> (int length.Value)
                body.ReadExactly(bytes, 0, bytes.Length)
                received <- int64 bytes.Length
                Some bytes
        with error ->
            eprintfn "GET %s: %s" path error.Message
            None
    calls.Add { Name = path; Limit = limit; Received = received }
    result

// ---- Store ------------------------------------------------------------------

let imagePath = inTemp "store.img"

/// Unbuffered and exclusively locked.
let openImage (mode: FileMode) = new FileStream(imagePath, mode, FileAccess.ReadWrite, FileShare.None, 0)

let backendOf (disk: FileStream) : BlockLease.BlockBackend =
    let blockSize = int64 BlockLease.BlockSize
    let total = disk.Length / blockSize
    let seek block =
        let ok = block >= 0L && block < total
        if ok then disk.Position <- block * blockSize
        ok
    { TotalBlocks = total
      ReadBlock = fun block target offset ->
          if not (seek block) then false
          else
              disk.ReadExactly(target, offset, BlockLease.BlockSize)
              true
      WriteBlock = fun block source offset ->
          if not (seek block) then false
          else
              disk.Write(source, offset, BlockLease.BlockSize)
              true
      Flush = fun () ->
          disk.Flush true
          true }

let createImage () =
    use disk = openImage FileMode.CreateNew
    disk.SetLength ImageBytes
    Packages.createStore (backendOf disk) ImageMaxPackages |> package "create store" |> ignore

/// Mount the image from a new file handle, and close it afterwards.
let withStore (action: Packages.PackageStore -> 'T) : 'T =
    use disk = openImage FileMode.Open
    Packages.mountStore (backendOf disk) |> package "mount store" |> action

/// Offset in the image of the only occurrence of `needle`.
let findOnly (needle: byte[]) : int64 =
    use file = File.OpenRead imagePath
    let window = 1 <<< 20
    let buffer = Array.zeroCreate<byte> (window + needle.Length - 1)
    let found = ResizeArray<int64>()
    let mutable at = 0L
    while at < file.Length do
        file.Position <- at
        let count = file.ReadAtLeast(Span<byte>(buffer), buffer.Length, false)
        let mutable start = 0
        while start >= 0 && start < count do
            let hit = MemoryExtensions.IndexOf(ReadOnlySpan<byte>(buffer, start, count - start), ReadOnlySpan<byte>(needle))
            if hit < 0 then start <- -1
            else
                found.Add(at + int64 (start + hit))
                start <- start + hit + 1
        at <- at + int64 window
    require (found.Count = 1) $"stored chunk found {found.Count} times in the image, not once"
    found.[0]

let writeImageByte (at: int64) (value: byte) =
    use disk = openImage FileMode.Open
    disk.Position <- at
    disk.WriteByte value
    disk.Flush true

// ---- Releases ---------------------------------------------------------------

/// A published release. Assets lists its packages, except the app catalog, as
/// name, asset and file.
type Release = { Number: int64; Dir: string; Efi: string; Assets: (string * string * string) list }

let publish (cli: string) (packagePem: string) (bootPem: string) (source: Source) (number: int64) (efi: string) (write: string) : Release =
    let dir = inTemp $"release{number}"
    succeed "dotnet" ([ cli; "publish-boot"; dir; packagePem; bootPem; Target; string number; efi ]
                      @ source.Options @ appOption "pkg-write" "Write:640:440:sans" write) |> ignore
    { Number = number; Dir = dir; Efi = efi; Assets = source.Assets @ [ "pkg-write", "app.rbo", write ] }

/// Delete the objects and chunks of a release that will not be served again.
let dropPayload (release: Release) =
    for name in [ "boot"; "objects" ] do Directory.Delete(Path.Combine(release.Dir, name), true)

// The digests of everything that accepted releases have put in the store.
let storedObjects = HashSet<string>()
let storedChunks = HashSet<string>()

/// The objects of a release that the store lacks, as path and exact length.
let missingObjects (release: Release) : (string * int) list =
    [ for path in Directory.GetFiles(Path.Combine(release.Dir, "objects")) do
        let digest = Path.GetFileName path
        if not (storedObjects.Contains digest) then yield ("objects/" + digest, fileLength path) ]

/// The first copy of each distinct chunk that the store lacks, as path and exact
/// length, from the image itself; and the digests of all its chunks.
let missingChunks (efi: string) : (string * int) list * HashSet<string> =
    let length = fileLength efi
    use file = File.OpenRead efi
    let buffer = Array.zeroCreate<byte> chunkBytes
    let digests = HashSet<string>()
    let missing = ResizeArray<string * int>()
    for index in 0 .. chunkCount length - 1 do
        let size = chunkSize length index
        file.ReadExactly(buffer, 0, size)
        let digest = Convert.ToHexString(SHA256.HashData(ReadOnlySpan<byte>(buffer, 0, size)))
        if digests.Add digest && not (storedChunks.Contains digest) then missing.Add(($"boot/{index}", size))
    List.ofSeq missing, digests

// ---- Checks -----------------------------------------------------------------

/// The signed inputs in the order they must be fetched, with the limits of
/// package_release.fs.
let metadata = [ "boot.manifest", 16465; "boot.sig", 64; "manifest", 262144; "manifest.sig", 64 ]

/// Print the count and body bytes of served requests by kind.
let report (what: string) (accepted: bool) (served: Served list) =
    let split (belongs: string -> bool) =
        let chosen = served |> List.filter (fun s -> belongs s.Path)
        $"{chosen.Length} GET {chosen |> List.sumBy (fun s -> s.Body)} B"
    let isObject (path: string) = path.StartsWith("objects/", StringComparison.Ordinal)
    let isChunk (path: string) = path.StartsWith("boot/", StringComparison.Ordinal)
    let verdict = if accepted then "retained" else "refused"
    printfn "%s: %s" what verdict
    printfn "  metadata %s | objects %s | EFI %s | total %s"
        (split (fun path -> not (isObject path || isChunk path))) (split isObject) (split isChunk) (split (fun _ -> true))

let run () =
    let source =
        match inputOption with
        | Some dir -> realSource dir
        | None -> generatedSource ()
    let baseLength = fileLength source.Efi
    let fullChunks = baseLength / chunkBytes
    require (fullChunks >= 2) "the EFI image must have at least two whole chunks"
    require (baseLength + chunkBytes <= PackageRelease.MaxBootBytes) "the EFI image leaves no room for a repeated chunk"
    require (not (sameBytes (File.ReadAllBytes source.Write) (File.ReadAllBytes source.WriteFinal)))
        "both versions of the Write app are the same"

    let packagePem, packagePublic = createKey "package"
    let bootPem, bootPublic = createKey "boot"
    let verifyPackage, verifyBoot = verifyWith packagePublic, verifyWith bootPublic
    let cli = match cliOption with Some path -> path | None -> buildCli ()
    require (File.Exists cli) $"no CLI at {cli}"
    let publish = publish cli packagePem bootPem source
    createImage ()

    let server = startServer ()
    use handler = new SocketsHttpHandler(AllowAutoRedirect = false, UseCookies = false, UseProxy = false)
    use http = new HttpClient(handler, Timeout = TimeSpan.FromMinutes 5.0)

    /// Retain what `site` offers from a fresh mount. The first `signedInputs` metadata
    /// files and then exactly `payload`, in any order, must be requested, each with
    /// its exact limit.
    let transfer what (site: Site) (highWater: int64) (signedInputs: int) (payload: (string * int) list) (accepted: bool) =
        server.Offer site
        calls.Clear()
        let retained =
            withStore (fun store ->
                PackageRelease.retainGeneration store Key Target highWater verifyPackage verifyBoot
                    (fetchFrom http server.Port))
        let served = server.Take ()
        report what retained served
        let made = List.ofSeq calls
        require (retained = accepted) $"{what}: wrong result"
        require (served |> List.forall (fun s -> s.Status = 200)) $"{what}: a request failed"
        // The server saw the callback's requests and bytes, and nothing else.
        require ([ for s in served -> s.Path, s.Body ] = [ for c in made -> c.Name, c.Received ])
            $"{what}: server and client disagree"
        let asked = [ for c in made -> c.Name, c.Limit ]
        require (asked.Length = signedInputs + payload.Length) $"{what}: wrong number of requests: %A{asked}"
        require (List.take signedInputs asked = List.take signedInputs metadata) $"{what}: wrong metadata requests: %A{asked}"
        require (List.sort (List.skip signedInputs asked) = List.sort payload) $"{what}: wrong payload requests: %A{asked}"
        for call in List.skip signedInputs made do
            require (call.Received = int64 call.Limit) $"{what}: wrong length of {call.Name}"

    /// Check from a fresh mount that exactly `release` is retained: its number, EFI
    /// image and package contents. Returns the digest of every package by name.
    let selected what (release: Release) : Map<string, string> =
        withStore (fun store ->
            let os =
                PackageRelease.openGeneration store Key Target verifyPackage verifyBoot
                |> some $"{what}: open generation {release.Number}"
            try
                require (PackageRelease.generation os = release.Number) $"{what}: wrong generation"
                require (PackageRelease.indexedGeneration os) $"{what}: no chunk index"
                let length = fileLength release.Efi
                require (PackageRelease.payloadLength os = length) $"{what}: wrong EFI length"
                for index in 0 .. chunkCount length - 1 do
                    let at, size = index * chunkBytes, chunkSize length index
                    let stored = PackageRelease.readPayload os at size |> some $"{what}: read EFI chunk {index}"
                    require (sameBytes stored (readAt release.Efi (int64 at) size)) $"{what}: wrong EFI chunk {index}"
                let grant = PackageRelease.closure os |> some $"{what}: closure"
                let digestOf name =
                    let view = Packages.resolve grant name |> package $"{what}: resolve {name}"
                    view, (Packages.manifest view |> package $"{what}: manifest of {name}").Ref.DigestHex
                let digests =
                    [ for name, asset, path in release.Assets do
                        let view, digest = digestOf name
                        let stored = Packages.openAsset view asset |> package $"{what}: {name}"
                        require (sameBytes stored (File.ReadAllBytes path)) $"{what}: wrong bytes of {name}"
                        yield (name, digest) ]
                Map.ofList (("rbt-apps", snd (digestOf "rbt-apps")) :: digests)
            finally
                PackageRelease.closeGeneration os)

    let siteOf (release: Release) : Site = { Dir = release.Dir; Replaced = Map.empty }

    /// Retain a good release after `highWater`, which must fetch `objects` objects and
    /// `chunks` chunks that the store lacks. Returns its package digests.
    let update what (release: Release) (highWater: int64) (objects: int) (chunks: int) : Map<string, string> =
        let wantedObjects = missingObjects release
        let wantedChunks, digests = missingChunks release.Efi
        require (wantedObjects.Length = objects) $"{what}: the release has {wantedObjects.Length} new objects, not {objects}"
        require (wantedChunks.Length = chunks) $"{what}: the release has {wantedChunks.Length} new chunks, not {chunks}"
        transfer what (siteOf release) highWater metadata.Length (wantedObjects @ wantedChunks) true
        for path, _ in wantedObjects do storedObjects.Add(Path.GetFileName path) |> ignore
        storedChunks.UnionWith digests
        selected what release

    /// Refuse what `site` offers. `kept` must survive it.
    let refuse what (site: Site) (highWater: int64) (signedInputs: int) (payload: (string * int) list) (kept: Release) =
        transfer what site highWater signedInputs payload false
        selected $"after {what}" kept |> ignore

    try
        // Generation 1 fetches everything, but each distinct chunk only once.
        let g1 = publish 1L source.Efi source.Write
        let distinct = (snd (missingChunks source.Efi)).Count
        let packages = source.Assets.Length + 2 // with Write and the app catalog
        printfn "Payload: %d objects, EFI %d bytes in %d chunks, %d distinct" packages baseLength (chunkCount baseLength) distinct
        if inputOption.IsSome then require (packages = 11) "the real payload does not have 11 objects"
        let digests1 = update "g1 fresh import" g1 0L packages distinct
        dropPayload g1

        // Generation 2 has the same files.
        let g2 = publish 2L source.Efi source.Write
        let digests2 = update "g2 identical files" g2 1L 0 0
        require (digests2 = digests1) "g2: a package changed"
        dropPayload g2

        // Generation 3 has another Write app, and so another catalog.
        let g3 = publish 3L source.Efi source.WriteFinal
        let g3File (name: string) = File.ReadAllBytes(Path.Combine(g3.Dir, name))
        let g3With (name: string) (bytes: byte[]) : Site = { siteOf g3 with Replaced = Map.ofList [ name, bytes ] }
        let bootSignature = g3File "boot.sig"
        refuse "forged boot signature" (g3With "boot.sig" (flipLast bootSignature)) 2L 4 [] g2
        refuse "short boot signature" (g3With "boot.sig" (Array.take 63 bootSignature)) 2L 4 [] g2
        refuse "altered boot index" (g3With "boot.manifest" (flipLast (g3File "boot.manifest"))) 2L 4 [] g2
        let writeObject =
            let bytes = File.ReadAllBytes source.WriteFinal
            let version = (Packages.sha256Hex bytes).Substring(0, 24)
            "objects/" + Packages.singleEntrypointDigest "pkg-write" version "app.rbo" bytes
        let encoded = g3File writeObject
        refuse "corrupt object" (g3With writeObject (flipLast encoded)) 2L 4 [ writeObject, encoded.Length ] g2
        let digests3 = update "g3 one changed app" g3 2L 2 0
        for KeyValue(name, digest) in digests3 do
            let isChanged = name = "pkg-write" || name = "rbt-apps"
            require ((digests2.[name] <> digest) = isChanged) $"g3: wrong digest of {name}"
        dropPayload g3

        // Generation 4 changes one byte in a middle chunk of the EFI image.
        let middle = fullChunks / 2
        // Away from the ends of a block, wherever the chunk starts in its package.
        let changedAt = int64 middle * int64 chunkBytes + 525288L
        let efi4 = inTemp "g4.efi"
        copyWithChange source.Efi efi4 changedAt
        let g4 = publish 4L efi4 source.WriteFinal
        let middlePath = $"boot/{middle}"
        let corrupted : Site =
            { siteOf g4 with
                Replaced = Map.ofList [ middlePath, flipLast (File.ReadAllBytes(Path.Combine(g4.Dir, middlePath))) ] }
        refuse "corrupt EFI chunk" corrupted 3L 4 [ middlePath, chunkBytes ] g3
        update "g4 one changed EFI byte" g4 3L 0 1 |> ignore
        dropPayload g4

        // Generation 5 has the whole chunks in reverse, the first of them once more, and
        // then the same tail.
        let efi5 = inTemp "g5.efi"
        let hasTail = baseLength % chunkBytes <> 0
        if not hasTail then printfn "Note: this EFI image has no short tail"
        let order = [ fullChunks - 1 .. -1 .. 0 ] @ [ fullChunks - 1 ] @ (if hasTail then [ fullChunks ] else [])
        assembleChunks efi4 efi5 order
        let g5 = publish 5L efi5 source.WriteFinal
        update "g5 reordered and repeated EFI chunks" g5 4L 0 0 |> ignore
        File.Delete efi4

        refuse "replay of g5" (siteOf g5) 5L 4 [] g5
        refuse "replay of g1" (siteOf g1) 5L 4 [] g5

        // Correctly signed metadata for generation 6 with the contents of 5 but its own
        // chunk index. The CLI cannot publish a wrong index, so it is signed here.
        let manifest = File.ReadAllBytes(Path.Combine(g5.Dir, "manifest"))
        for i in 0 .. 7 do manifest.[16 + i] <- (if i = 0 then 6uy else 0uy) // i64 generation
        let envelope5 = File.ReadAllBytes(Path.Combine(g5.Dir, "boot.manifest"))
        let efiDigest = Array.sub envelope5 45 32
        let entries = Array.chunkBySize 64 (Array.skip 81 envelope5)
        let siteWith (index: byte[][]) : Site =
            let envelope =
                PackageRelease.encodeBootIndexed manifest (fileLength efi5) efiDigest index |> some "encode boot index"
            { Dir = g5.Dir
              Replaced =
                Map.ofList
                    [ "boot.manifest", envelope
                      "boot.sig", signWith bootPem envelope
                      "manifest", manifest
                      "manifest.sig", signWith packagePem manifest ] }
        /// The index with every copy of the first entry replaced.
        let replacingFirst (entry: byte[]) = entries |> Array.map (fun other -> if other = entries.[0] then entry else other)
        let firstChunk = [ "boot/0", chunkBytes ]
        let otherChunk = readAt efi5 0L chunkBytes |> flipLast |> PackageRelease.chunkCommitment |> some "commit to a chunk"
        refuse "signed index of another chunk" (siteWith (replacingFirst otherChunk)) 5L 4 firstChunk g5
        refuse "signed index with a wrong package digest" (siteWith (replacingFirst (flipAt 32 entries.[0]))) 5L 4 firstChunk g5
        let second =
            seq { 1 .. fullChunks - 1 } |> Seq.tryFind (fun i -> entries.[i] <> entries.[0])
            |> some "find two different whole chunks"
        let swapped = Array.copy entries
        swapped.[0] <- entries.[second]
        swapped.[second] <- entries.[0]
        // Both chunks are installed, so only the digest of the whole image is wrong.
        refuse "signed index in the wrong order" (siteWith swapped) 5L 4 [] g5
        // The same metadata with the right index is accepted.
        let g6, site6 = { g5 with Number = 6L }, siteWith entries
        transfer "g6 correct index signed here" site6 5L 4 [] true
        selected "g6" g6 |> ignore

        // Damage the only stored copy of the chunk that generation 4 added. In g5.efi it
        // is at the mirrored position.
        let storedAt = int64 (fullChunks - 1 - middle) * int64 chunkBytes + changedAt % int64 chunkBytes
        let needle = readAt efi5 storedAt 1024
        let imageAt = findOnly needle
        writeImageByte imageAt (needle.[0] ^^^ 1uy)
        withStore (fun store ->
            require (PackageRelease.openGeneration store Key Target verifyPackage verifyBoot).IsNone
                "a generation with a damaged chunk opened")
        // Neither does an update trust the damaged copy, or fetch over it.
        transfer "stored chunk corrupt" site6 5L 4 [] false
        writeImageByte imageAt needle.[0]
        selected "g6 repaired" g6 |> ignore
        printfn "Generation transfer: GETs, limits, reuse, signatures, corruption, replay, wrong indexes and cold remounts passed"
    finally
        server.Stop ()

try run ()
finally Directory.Delete(temp, true)
