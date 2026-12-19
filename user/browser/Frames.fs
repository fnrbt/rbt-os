// Host only: the browser VM executes JS and produces a display list, not pixels.
module Frames

open System
open System.IO
module VmWire = Browser.VmWire

// Keep managed VM diagnostics off the binary channel.
Console.SetOut(Console.Error)
// The snapshot key covers all DLLs in the browser's application directory.
AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", Path.GetDirectoryName(Environment.GetEnvironmentVariable "JS_SNAPSHOT_LOAD"))
App.EngineVm.Document.InitializeWorker()
let html = File.ReadAllText(Path.Combine(__SOURCE_DIRECTORY__, "tile.html"))
let width, height = 320., 200.
match App.EngineVm.tryOpenDocumentWithViewport("https://tile.invalid/", html, width, height, 1.) with
| Error reason -> failwith reason
| Ok doc ->
    try
        use input = Console.OpenStandardInput()
        use output = new BinaryWriter(Console.OpenStandardOutput())
        let sendFrame () =
            let frame = doc.Tick(width, height, 1., 0., 0.)
            // Equal chunk and payload limits ensure a single length-prefixed write.
            let writer = VmWire.createWriter 256 256 (fun data count ->
                output.Write(uint32 count)
                output.Write(data, 0, count)
                output.Flush())
            VmWire.writeDrawOps writer (fun _ -> failwith "Unexpected image in tile") frame.Ops
            VmWire.flushWriter writer
        sendFrame ()
        let mutable key = input.ReadByte()
        while key <> -1 do
            if key = 0x20 then
                let result = doc.Input(VmWire.KeyDown(" ", false, false))
                if not result.Handled then failwith "Page did not handle Space"
                doc.Input(VmWire.KeyUp(" ", false, false)) |> ignore
                sendFrame ()
            key <- input.ReadByte()
    finally
        doc.Dispose()
