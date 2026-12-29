module Program

open System
open System.IO

let generate check output (wirePath: string) (path: string) =
    let suffix = ".protocol.fs"
    if not (path.EndsWith(suffix, StringComparison.Ordinal)) then failwithf "expected *%s: %s" suffix path
    let target = Path.Combine(output, Path.GetFileNameWithoutExtension(path) + ".g.fs")
    let schema = Reader.read (Path.GetFullPath wirePath) (Path.GetFullPath path)
    Schema.validate schema
    let source = Emitter.emit schema (Schema.fingerprint schema)
    // Compile one module, not the declaration and a second bindings module.
    let contents = (File.ReadAllText(path) + "\n" + source).ReplaceLineEndings("\n")
    if not (File.Exists target && File.ReadAllText target = contents) then
        if check then failwithf "%s is stale" target
        let temp = target + "." + Guid.NewGuid().ToString("N")
        try
            File.WriteAllText(temp, contents)
            File.Move(temp, target, true)
        finally
            File.Delete temp

[<EntryPoint>]
let main args =
    try
        let check, paths = match Array.toList args with "--check" :: paths -> true, paths | paths -> false, paths
        match paths with
        | "--out" :: output :: (_ :: _ as inputs) ->
            if not check then Directory.CreateDirectory output |> ignore
            for path in inputs do generate check output "lib/protocols/Wire.fs" path
        | _ -> failwith "usage: ProtocolGen [--check] --out DIR <name>.protocol.fs ... (from repository root)"
        0
    with ex ->
        eprintfn "protocolgen: %s" ex.Message
        1
