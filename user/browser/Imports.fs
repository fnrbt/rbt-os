// Observe host binding phases without logging addresses or polluting COM2.
module Imports

module Slots = Js.Asm.Memory.ImportSlots

let private readSlots () =
    Slots.entries () |> Array.map (fun (key, _) -> key, Slots.get key <> 0L)

let private describe stage slots =
    let missing = slots |> Array.sumBy (fun (_, bound) -> if bound then 0 else 1)
    eprintfn "[imports] %s: %d slots, %d unbound" stage slots.Length missing

let private report restored initialized () =
    let live = readSlots ()
    describe "snapshot" restored
    describe "worker" initialized
    describe "first tick" live
    restored
    |> Array.countBy (fun (key: string, _) -> key.Split(':').[0])
    |> Array.iter (fun (kind, count) -> eprintfn "[imports] %s %d" kind count)
    for i = 0 to live.Length - 1 do
        let key, bound = live.[i]
        let source =
            if not bound then "unbound"
            elif i >= restored.Length then "new"
            elif snd restored.[i] then "load"
            elif i < initialized.Length && snd initialized.[i] then "worker"
            else "document"
        eprintfn "[imports] %3d %-8s %s" i source key

let initializeWorker () =
    if System.Environment.GetEnvironmentVariable("BROWSER_IMPORTS") <> "1" then
        App.EngineVm.Document.InitializeWorker()
        ignore
    else
        let mutable restored = [||]
        let previous = Js.Runtime.Snapshot.phaseProbe
        Js.Runtime.Snapshot.phaseProbe <- fun phase ->
            previous phase
            if phase = "snapshot.load.relocations-imports" then restored <- readSlots ()
        try App.EngineVm.Document.InitializeWorker()
        finally Js.Runtime.Snapshot.phaseProbe <- previous
        if restored.Length = 0 then failwith "no snapshot import table restored"
        report restored (readSlots ())
