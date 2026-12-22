module FakeGpu.Vfu.Program

open FakeGpu
open FakeGpu.Vfu

/// Device model selection:
///   (default)     Intel i915 model from FakeGpu.Core (flags parsed by ModelOptions.parse)
///   --model stub  built-in StubModel (frontend self-test)
[<EntryPoint>]
let main argv =
    let opts =
        try FrontendOptions.parse argv
        with ex ->
            eprintfn "[vfio-fakegpu] %s" ex.Message
            exit 2
    let model: IPciDeviceModel =
        match opts.Model with
        | Some "stub" -> StubModel() :> _
        | Some "intel" | None -> IntelModel.createWithLog (ModelOptions.parse argv) Log.raw
        | Some other ->
            eprintfn "[vfio-fakegpu] unknown --model %s (expected intel or stub)" other
            exit 2
    try
        VfuFrontend(opts, model).Run()
    with ex ->
        Log.line ("fatal: " + ex.ToString())
        1
