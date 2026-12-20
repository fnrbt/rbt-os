// Host only: the browser VM executes JS and produces a display list, not pixels.
module Frames

open System
open System.IO
module VmWire = Browser.VmWire

// Keep managed VM diagnostics off the binary channel.
Console.SetOut(Console.Error)
// The snapshot key covers all DLLs in the browser's application directory.
AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", Path.GetDirectoryName(Environment.GetEnvironmentVariable "JS_SNAPSHOT_LOAD"))
let reportImports = Imports.initializeWorker ()
let html = File.ReadAllText(Path.Combine(__SOURCE_DIRECTORY__, "tile.html"))
let width, height = 320., 200.
let profile =
    match Environment.GetCommandLineArgs() with
    | [| _ |] -> None
    | [| _; "left" |] -> Some "left"
    | [| _; "right" |] -> Some "right"
    | _ -> invalidArg "profile" "Expected left or right"
match App.EngineVm.tryOpenDocumentWithViewport("https://tile.invalid/", html, width, height, 1.) with
| Error reason -> failwith reason
| Ok doc ->
    try
        use input = Console.OpenStandardInput()
        use output = Console.OpenStandardOutput()
        let header = Array.zeroCreate<byte> 4
        if profile = Some "right" then
            doc.EvaluateString("document.getElementById('tile').classList.add('right')") |> ignore
        let sendFrame () =
            let frame = doc.Tick(width, height, 1., 0., 0.)
            // Report the actual DOM state, never a guess based on input keys.
            let tag =
                match profile with
                | None -> 0uy
                | Some _ ->
                    match doc.EvaluateString("document.getElementById('tile').classList.contains('right') ? 'right' : 'left'") with
                    | "left" -> 0x80uy
                    | "right" -> 0x81uy
                    | result -> failwithf "Unexpected tile state: %s" result
            // Equal chunk and payload limits ensure a single length-prefixed write.
            let writer = VmWire.createWriter 256 256 (fun data count ->
                if not (Rbt.Stdlib.BitConverter.TryWriteBytes(header, count)) then failwith "Short frame header"
                header.[3] <- tag
                output.Write(header, 0, header.Length)
                output.Write(data, 0, count)
                output.Flush())
            VmWire.writeDrawOps writer (fun _ -> failwith "Unexpected image in tile") frame.Ops
            VmWire.flushWriter writer
        sendFrame ()
        reportImports ()
        let mutable key = input.ReadByte()
        while key <> -1 do
            if key >= 32 && key < 127 then
                let text = string (char key)
                doc.Input(VmWire.KeyDown(text, false, false)) |> ignore
                doc.Input(VmWire.KeyUp(text, false, false)) |> ignore
                sendFrame ()
            key <- input.ReadByte()
    finally
        doc.Dispose()
