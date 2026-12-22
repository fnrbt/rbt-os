/// Lossless JSONL event trace (--trace-jsonl), same format as
/// scripts/fake_gpu_vfio_user.py `_jsonl` (see models/gpu/harness/reference/README.md).
/// The frontend emits read/write/cfg_read/cfg_write/irq/dma_map/dma_unmap/reset/finish.
namespace FakeGpu.Vfu

open System
open System.IO
open System.Security.Cryptography
open System.Text
open FakeGpu

type JsonVal =
    | JInt of int64
    | JUInt of uint64
    | JBool of bool
    | JStr of string

type JsonlTrace(path: string, hashOver: int) =
    let gate = obj ()
    let sw = Diagnostics.Stopwatch.StartNew()
    let mutable writer = new StreamWriter(path, false, UTF8Encoding(false))
    let mutable seq = 0L
    let hex (buf: byte[]) off len = Convert.ToHexString(buf, off, len).ToLowerInvariant()
    let jsonStr (sb: StringBuilder) (s: string) =
        sb.Append('"') |> ignore
        for c in s do
            match c with
            | '"' -> sb.Append("\\\"") |> ignore
            | '\\' -> sb.Append("\\\\") |> ignore
            | '\n' -> sb.Append("\\n") |> ignore
            | '\r' -> sb.Append("\\r") |> ignore
            | '\t' -> sb.Append("\\t") |> ignore
            | c when c < ' ' || c > '~' -> sb.Append(sprintf "\\u%04x" (int c)) |> ignore
            | c -> sb.Append(c) |> ignore
        sb.Append('"') |> ignore
    let rec jsonObj (sb: StringBuilder) (o: obj) =
        let inv = Globalization.CultureInfo.InvariantCulture
        match o with
        | null -> sb.Append("null") |> ignore
        | :? bool as b -> sb.Append(if b then "true" else "false") |> ignore
        | :? string as s -> jsonStr sb s
        | :? array<byte> as b -> jsonStr sb (hex b 0 b.Length)
        | :? int as i -> sb.Append(i) |> ignore
        | :? int64 as i -> sb.Append(i) |> ignore
        | :? uint32 as i -> sb.Append(i) |> ignore
        | :? uint64 as i -> sb.Append(i) |> ignore
        | :? int16 as i -> sb.Append(i) |> ignore
        | :? uint16 as i -> sb.Append(i) |> ignore
        | :? byte as i -> sb.Append(i) |> ignore
        | :? sbyte as i -> sb.Append(i) |> ignore
        | :? float as f -> sb.Append(f.ToString("R", inv)) |> ignore
        | :? float32 as f -> sb.Append((float f).ToString("R", inv)) |> ignore
        | :? JsonVal as v ->
            (match v with
             | JInt i -> sb.Append(i) |> ignore
             | JUInt u -> sb.Append(u) |> ignore
             | JBool b -> sb.Append(if b then "true" else "false") |> ignore
             | JStr s -> jsonStr sb s)
        | :? ((string * obj) list) as fields ->
            sb.Append('{') |> ignore
            fields |> List.iteri (fun i (k, v) ->
                if i > 0 then sb.Append(',') |> ignore
                jsonStr sb k
                sb.Append(':') |> ignore
                jsonObj sb v)
            sb.Append('}') |> ignore
        | :? Collections.IDictionary as d ->
            sb.Append('{') |> ignore
            let mutable first = true
            for k in d.Keys do
                if not first then sb.Append(',') |> ignore
                first <- false
                jsonStr sb (string k)
                sb.Append(':') |> ignore
                jsonObj sb d.[k]
            sb.Append('}') |> ignore
        | :? Collections.IEnumerable as e ->
            sb.Append('[') |> ignore
            let mutable first = true
            for x in e do
                if not first then sb.Append(',') |> ignore
                first <- false
                jsonObj sb x
            sb.Append(']') |> ignore
        | o -> jsonStr sb (string o)

    let write (ev: string) (emitFields: StringBuilder -> unit) =
        lock gate (fun () ->
            if not (isNull writer) then
                let sb = StringBuilder(128)
                let t = Math.Round(sw.Elapsed.TotalSeconds, 6)
                sb.Append("{\"seq\":").Append(seq).Append(",\"t\":")
                  .Append(t.ToString("0.0#####", Globalization.CultureInfo.InvariantCulture))
                  .Append(",\"ev\":") |> ignore
                jsonStr sb ev
                emitFields sb
                sb.Append('}') |> ignore
                seq <- seq + 1L
                writer.Write(sb.Append('\n').ToString())
                writer.Flush())

    member _.Event(ev: string, fields: (string * JsonVal) list) =
        write ev (fun sb ->
            for (k, v) in fields do
                sb.Append(',') |> ignore
                jsonStr sb k
                sb.Append(':') |> ignore
                jsonObj sb (box v))

    /// Model events (dsb_exec, vblank, sample, ...): same lock and seq counter as access events.
    interface IEventSink with
        member _.Emit(ev, fields) =
            write ev (fun sb ->
                for (k, v) in fields do
                    sb.Append(',') |> ignore
                    jsonStr sb k
                    sb.Append(':') |> ignore
                    jsonObj sb v)

    member this.Access(ev: string, region: int, off: uint64, buf: byte[], bufOff: int, len: int) =
        if hashOver >= 0 && len > hashOver then
            let h = SHA256.HashData(ReadOnlySpan(buf, bufOff, len))
            this.Event(ev, [ "region", JInt(int64 region); "off", JUInt off; "len", JInt(int64 len)
                             "sha256", JStr(Convert.ToHexString(h).ToLowerInvariant()) ])
        else
            this.Event(ev, [ "region", JInt(int64 region); "off", JUInt off; "len", JInt(int64 len)
                             "val", JStr(hex buf bufOff len) ])

    member _.Close() =
        lock gate (fun () ->
            if not (isNull writer) then
                writer.Dispose()
                writer <- null)
