/// Register names for logs: the generated table regs/raven_regnames.txt
/// (embedded resource "raven_regnames.txt").
namespace FakeAmd

open System.Collections.Generic
open System.IO
open System.Reflection

module RegNames =
    let private table : Lazy<Dictionary<int, string>> =
        lazy (
            let d = Dictionary<int, string>()
            let asm = Assembly.GetExecutingAssembly()
            let name = asm.GetManifestResourceNames() |> Array.tryFind (fun n -> n.EndsWith "raven_regnames.txt")
            match name with
            | Some n ->
                use s = asm.GetManifestResourceStream n
                use r = new StreamReader(s)
                let mutable line = r.ReadLine()
                while not (isNull line) do
                    let sp = line.IndexOf ' '
                    if sp > 0 then
                        let a = System.Convert.ToInt32(line.Substring(0, sp), 16)
                        let nm = line.Substring(sp + 1)
                        match d.TryGetValue a with
                        | true, prev -> d.[a] <- prev + "|" + nm
                        | _ -> d.[a] <- nm
                    line <- r.ReadLine()
            | None -> ()
            d)

    /// "Gc.GRBM_STATUS(0x8010)" style name for a dword address.
    let name (dw: int) =
        match table.Force().TryGetValue dw with
        | true, n -> $"""{n}(0x{dw:x5})"""
        | _ -> $"""reg(0x{dw:x5})"""
