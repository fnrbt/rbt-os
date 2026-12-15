/// Wycheproof JSON loader (vectors/ holds the public C2SP Wycheproof v1 files).
module CryptoTest.Wycheproof

open System
open System.IO
open System.Text.Json

type WTest = { Id: int; Group: JsonElement; T: JsonElement; Result: string }

let vectorDir =
    let candidates = [ Path.Combine(AppContext.BaseDirectory, "vectors")
                       Path.Combine(__SOURCE_DIRECTORY__, "vectors") ]
    candidates |> List.find Directory.Exists

let load (file: string) : WTest list =
    let doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(vectorDir, file)))
    [ for g in doc.RootElement.GetProperty("testGroups").EnumerateArray() do
        for t in g.GetProperty("tests").EnumerateArray() do
            yield { Id = t.GetProperty("tcId").GetInt32(); Group = g; T = t; Result = t.GetProperty("result").GetString() } ]

let str (e: JsonElement) (name: string) = e.GetProperty(name).GetString()
let hexOf (e: JsonElement) (name: string) = Convert.FromHexString(str e name)
let intOf (e: JsonElement) (name: string) = e.GetProperty(name).GetInt32()
let has (e: JsonElement) (name: string) = let mutable v = Unchecked.defaultof<JsonElement> in e.TryGetProperty(name, &v)
