module Development.Worker

open System
open System.IO
open System.Text
open Rbt.Compiler.FSharpFrontend

// One invocation per UserProcess. The mounted package is read only. The PAL
// supplies a private RAM filesystem; it never sees the editor's profile grant.
// For a host-side differential test, pass a private directory as argv[0].
let private compile root package (request: byte[]) =
    if request.Length < 1 || request.Length > 256 * 1024 + 1 || request.[0] > 1uy then
        invalidArg "request" "Expected build (0) or run (1) followed by Main.fs"
    let run = request.[0] = 1uy
    let path name = Path.Combine(root, name)
    let source = path "Main.fs"
    let prelude = path "Prelude.fs"
    let target = path "Main.rbo"
    // The pin calls GetProjectOptionsFromScript on the FIRST file. Keep
    // directives in untrusted source out of script/dependency resolution.
    File.WriteAllText(prelude, "module ProjectPrelude\n")
    File.WriteAllBytes(source, ReadOnlySpan<byte>(request, 1, request.Length - 1))
    // No project evaluation, SDK search for references, or dependency restore.
    let refs = File.ReadAllLines(Path.Combine(package, "references.txt")) |> Array.map (fun name -> Path.Combine(package, name))
    ProjectResolve.recordInputProject
        { ProjectPath = path "Main.fsproj"; TargetPath = target; TargetRefPath = ""
          Sources = [prelude; source]; AppEntryPoint = None; SourcePackages = []; References = List.ofArray refs }
    use stdout = new StringWriter()
    use stderr = new StringWriter()
    let oldOut, oldErr = Console.Out, Console.Error
    let status =
        try
            Console.SetOut stdout
            Console.SetError stderr
            let args = if run then [| "--run"; prelude; source |] else [| "-o"; target; prelude; source |]
            Rbtc.Program.main args
        finally
            Console.SetOut oldOut
            Console.SetError oldErr
    let output = stdout.ToString()
    let errors = stderr.ToString()
    let unresolved = not run && status = 0 && not (output.TrimEnd().EndsWith("undefined:", StringComparison.Ordinal))
    let ok = status = 0 && not unresolved
    let log = if ok then output + errors else errors + output
    if ok && not run && FileInfo(target).Length > 2L * 1024L * 1024L then failwith "Main.rbo exceeds workspace object limit"
    ok, log, (if ok && not run then File.ReadAllBytes target else [||])

[<EntryPoint>]
let main args =
    let root, package = if args.Length = 1 then Path.GetFullPath args.[0], AppContext.BaseDirectory else "/", "/pkg"
    let ok, log, artifact =
        try compile root package (File.ReadAllBytes(Path.Combine(root, "build.req")))
        with ex -> false, ex.Message, [||]
    // Closing the response file is the PAL completion event. A malformed or
    // interrupted reply must never be accepted as a successful build.
    let text = Encoding.ASCII.GetBytes(if log.Length > 16384 then log.Substring(0, 16370) + "\n[truncated]" else log)
    use reply = new BinaryWriter(File.Create(Path.Combine(root, "build.res")))
    reply.Write(0x31434252) // RBC1
    reply.Write(if ok then 0 else 1)
    reply.Write(text.Length)
    reply.Write(artifact.Length)
    reply.Write(text)
    reply.Write(artifact)
    if ok then 0 else 1
