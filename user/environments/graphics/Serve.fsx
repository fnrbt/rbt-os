// stdin: consecutive Render/1 envelopes. stdout: the submitRender result for each one, as a
// little-endian int64 (0 success, >0 byte count followed by that readback, -1 failure).
#load "Hardware.fsx"

open System
open System.Buffers.Binary

let input = Console.OpenStandardInput()
let output = Console.OpenStandardOutput()
// stdout carries only replies; divert any managed library logging.
Console.SetOut Console.Error

let reply (status: int64) (bytes: byte[]) =
    let head: byte[] = Array.zeroCreate 8
    BinaryPrimitives.WriteInt64LittleEndian(Span<byte>(head), status)
    output.Write(head, 0, head.Length)
    output.Write(bytes, 0, bytes.Length)
    output.Flush()

let serve () =
    use host = new Hardware.Host()
    let fail (message: string) =
        eprintfn "%s" message
        reply -1L Array.empty
        1
    let rec next () =
        match Hardware.readFrame input with
        | Error message -> fail message
        | Ok Option.None -> 0
        | Ok(Some frame) ->
            match host.Submit(frame, frame.Length) with
            | Error message -> fail message
            | Ok bytes ->
                reply (int64 bytes.Length) bytes
                next ()
    let status = next ()
    eprintfn "hardware submissions: %d, readbacks: %d" host.Submissions host.Readbacks
    status

let status =
    try serve ()
    with error ->
        eprintfn "%O" error
        1

exit status
