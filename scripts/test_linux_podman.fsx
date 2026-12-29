// Opt-in: make -C user/linux-guest test-podman (requires the locally staged SDK).
#load "../user/linux/LinuxCompartments.fs"
#load "../lib/wayland/wire.fs"
#load "../services/virtualization/hv_vsock.fs"

open System
open System.Diagnostics
open System.IO
open System.Net.Sockets
open System.Text
open LinuxCompartments

let test (agentPath: string) =
    let dir = Directory.CreateTempSubdirectory("rbt-sdk-")
    let socketPath = Path.Combine(dir.FullName, "agent.sock")
    use watcher = new FileSystemWatcher(dir.FullName, "agent.sock")
    use ready = new Threading.ManualResetEventSlim(false)
    watcher.Created.Add(fun _ -> ready.Set())
    watcher.EnableRaisingEvents <- true
    use agent = Process.Start(agentPath, [| "--host-unix"; socketPath |])
    try
        if not (ready.Wait(5000)) then failwith "guest agent did not bind"
        use socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
        socket.Connect(UnixDomainSocketEndPoint(socketPath))
        use stream = new NetworkStream(socket)
        let decoder = HvVsock.createRct1Decoder 327680
        let buffer = Array.zeroCreate<byte> 4096
        let transact json (timeout: int64) =
            let frame = (HvVsock.rct1EncodeText HvVsock.RCT1_SYSTEM_LINUX_REQUEST json).Value
            if frame.Length > 8192 then failwith "request exceeds bridge capacity"
            stream.ReadTimeout <- int timeout
            stream.Write(frame, 0, frame.Length)
            let rec receive () =
                let n = stream.Read(buffer, 0, buffer.Length)
                if n = 0 then failwith "agent disconnected"
                match HvVsock.rct1Feed decoder buffer 0 n with
                | Result.Ok [||] -> receive ()
                | Result.Ok [| reply |] ->
                    let text = Encoding.ASCII.GetString(reply.Payload)
                    if reply.MsgType = HvVsock.RCT1_RESP_OK then Ok text else Err text
                | other -> failwithf "bad agent frame: %A" other
            receive ()
        let op arg = transact (sprintf "{\"verb\":\"podman-build\",\"arg\":\"%s\"}" arg) 5000L
        for name in ["../escape"; "/etc/passwd"; "--privileged"; "a//b"; "a/../b"; "x;id"; "app.elf"] do
            match op "begin", op ("file:" + name) with
            | Ok _, Err _ -> ()
            | other -> failwithf "accepted %s: %A" name other
        match op "begin", op "file:x.c", op "data:abc", op "run", op "read" with
        | Ok _, Ok _, Err _, Err _, Err _ -> ()
        | other -> failwithf "corrupt transaction not discarded: %A" other
        // Include multiple request chunks, a nested header and an existing artifact.
        let files = Collections.Generic.Dictionary<string, byte[]>()
        let put name (text: string) = files.[name] <- Encoding.ASCII.GetBytes(text)
        put "Makefile" "app.elf: main.c\n\t$(CC) -O2 main.c -o app.elf\n"
        put "include/value.h" "#define VALUE 42\n"
        put "main.c" (String(' ', 8000) + "#include \"include/value.h\"\nvolatile int a[8192] = { VALUE };\nint main(void) { return a[0]; }\n")
        put "app.elf" "old"
        let project =
            { IsLive = fun () -> true
              IsWritable = fun () -> true
              ListDir = function "" -> Ok [|"Makefile"; "main.c"; "include"; "app.elf"|] | "include" -> Ok [|"value.h"|] | p -> failwith p
              Stat = function "include" -> Ok (true, 0L) | p -> Ok (false, files.[p].LongLength)
              ReadFile = fun p -> if p = "app.elf" then failwith "old artifact leaked" else Ok files.[p]
              WriteFile = fun p bytes ->
                  if p <> "app.elf" then failwith p
                  files.[p] <- bytes
                  Ok () }
        let build () = buildPodmanProject (fun _ -> Some project) (fun () -> true) transact "hello"
        match build () with
        | Err e -> failwith e
        | Ok row -> printfn "%s" row
        let artifact = files.["app.elf"]
        if artifact.Length < 32768 || BitConverter.ToUInt16(artifact, 18) <> 62us then failwith "missing multi-chunk ELF64 artifact"
        put "main.c" "#error expected-build-failure\n"
        match build () with
        | Err e when e.Contains("expected-build-failure") && obj.ReferenceEquals(files.["app.elf"], artifact) -> ()
        | other -> failwithf "failed build lost diagnostics or replaced app.elf: %A" other
    finally
        agent.Kill()
        agent.WaitForExit()
        dir.Delete(true)

test fsi.CommandLineArgs.[1]
