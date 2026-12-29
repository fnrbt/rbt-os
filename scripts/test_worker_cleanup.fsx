// Requires Rbt.Gpu.Software (Debug), and what VirglHost.fsx lists. No VM required.
// EGL_PLATFORM=surfaceless LIBGL_ALWAYS_SOFTWARE=1 dotnet fsi --exec scripts/test_worker_cleanup.fsx
//
// The worker's own request path over real VirGL sessions whose driver refuses to
// release a persistent texture. A lane that could not clean up is never reused.
#load "VirglHost.fsx"
#r "../../rbt-gpu/src/Software/bin/Debug/net10.0/Rbt.Gpu.Software.dll"
#load "../../rbt-gpu/src/Frontends/DxbcFormat.fs" "../../rbt-gpu/src/Frontends/DxbcAlu.fs" "../../rbt-gpu/src/Frontends/DxbcReader.fs"
#load "../../rbt-gpu/src/Frontends/D3D9Format.fs" "../../rbt-gpu/src/Frontends/D3D9Alu.fs" "../../rbt-gpu/src/Frontends/D3D9Reader.fs"
#load "../user/gpu-worker/Dxbc.fs" "../user/gpu-worker/Program.fs"

open System
open Rbt.Gpu.Device // CullMode.None shadows Option.None.
open Rbt.Gpu.Render
open Rbt.Gpu.Virgl
open Rbt.Gpu.VirglGpu1
open VirglHost

type Cmd = Protocol.Command

let ensure label condition = if not condition then failwith label

// --- frames -------------------------------------------------------------------

let texture: GpuTexture = { Id = 1UL }
let view: GpuTextureView = { Id = 2UL }
let oversized: GpuTexture = { Id = 100UL }

let frame (commands: Cmd array) =
    let batch: Protocol.Batch = { Serial = 1UL; Commands = Codec.encode commands |> unwrap; Grants = [||] }
    Service.encode batch 0u |> unwrap

let textureDesc width : TextureDescriptor =
    { Label = "cleanup"; Width = width; Height = 4u; DepthOrArrayLayers = 1u; MipLevelCount = 1u
      Dimension = TextureDimension.D2; Format = BGRA8Unorm; Usage = TextureUsage.RenderAttachment }

/// Clears the texture, which makes its storage persistent in the driver.
let clear id =
    let commands: GpuCommandBuffer = { Id = id }
    let attachment: RenderPassColorAttachment =
        { View = view; LoadOp = LoadOp.Clear; StoreOp = StoreOp.Store; ClearValue = { R = 1f; G = 0f; B = 0f; A = 1f } }
    let pass: RenderPassDescriptor =
        { Label = "cleanup"; ColorAttachments = [| attachment |]; DepthStencilAttachment = Option.None }
    [| Cmd.BeginEncoder; Cmd.BeginRenderPass pass; Cmd.EndRenderPass; Cmd.Finish commands; Cmd.Submit [| commands |] |]

let setup =
    let viewDesc: TextureViewDescriptor =
        { Format = Option.None; BaseMipLevel = 0u; MipLevelCount = 1u; BaseArrayLayer = 0u; ArrayLayerCount = 1u }
    frame (Array.append [| Cmd.CreateTexture(texture, textureDesc 4u); Cmd.CreateTextureView(view, texture, viewDesc) |] (clear 3UL))

let idle = frame [| Cmd.WaitIdle |]

/// Refused by the session, before the provider sees it.
let malformed =
    let bytes = Array.copy idle
    bytes[0] <- bytes[0] ^^^ 1uy
    bytes

/// Within the provider's limits, but refused by the device, so the provider closes itself.
let unsupported = frame [| Cmd.CreateTexture(oversized, textureDesc 4097u) |]

// --- worker -------------------------------------------------------------------

/// What worker_gpu_cap returns when there is no GPU. Only a lane that opens a session
/// by itself asks for it.
let cap: Lazy<int64> = lazy 0L
let lanes = Array.create (GpuWorker.MaxLane + 1) GpuWorker.Unopened

let send lane serial (bytes: byte[]) = GpuWorker.dispatch cap lanes lane serial bytes bytes.Length
/// A close from the trusted multiplexing host, as worker_recv tags it.
let reset lane = send (lane ||| GpuWorker.CloseFlag ||| GpuWorker.RecycleFlag) 0u [||]

let succeeds label (result: Result<GpuWorker.Completion, string>) =
    match result with
    | Ok(struct (kind, _, _, _, _)) when kind = GpuWorker.KindSuccess -> ()
    | other -> failwithf "%s: expected success; got %A" label other

let fails label (result: Result<GpuWorker.Completion, string>) =
    match result with
    | Error _ -> ()
    | other -> failwithf "%s: expected an error; got %A" label other

/// Opens a lane as openSession does, but on the host's virglrenderer, and leaves it
/// holding one persistent texture.
let openLane (lane: uint32) : Service.Session =
    let before = livePersistent ()
    let device = new VirglDevice(Gpu1Transport(submitImage, releaseTexture))
    let session = new Service.Session(device, Option.None, maxLiveBytes = GpuWorker.MaxLiveBytes)
    lanes[int lane] <-
        GpuWorker.Open
            { Session = session
#if RBT_GPU_QA
              Device = Some device
              DrawReported = false
#endif
            }
    send lane 1u setup |> succeeds "setup"
    ensure "Setup did not create one persistent texture" (livePersistent () = before + 1)
    ensure "An open session reports a failed cleanup" (not session.CleanupFailed)
    session

let disposeAgain label (session: Service.Session) =
    try (session :> IDisposable).Dispose()
    with e -> failwithf "%s: repeated Dispose raised: %s" label e.Message

// --- tests --------------------------------------------------------------------

/// `close` ends the lane while the driver refuses to release its texture.
let retires label lane (close: unit -> Result<GpuWorker.Completion, string>) =
    let session = openLane lane
    let held = livePersistent ()
    refuseRelease <- true
    close () |> fails label
    ensure (label + ": cleanup never reached the driver") (not refuseRelease)

    let stillRetired stage =
        let label = label + ", " + stage
        disposeAgain label session
        ensure (label + ": the failure was forgotten") session.CleanupFailed
        reset lane |> fails (label + ": reset")
        ensure (label + ": lane is not leaked") (lanes[int lane].IsLeaked)
        // Serial 1 would be accepted by a new session.
        match send lane 1u idle with
        | Ok(struct (kind, 0u, _, 0u, 0u)) when kind = GpuWorker.KindFailure -> ()
        | other -> failwithf "%s: retired lane answered %A" label other
        ensure (label + ": a new session was opened") (lanes[int lane].IsLeaked && not cap.IsValueCreated)
    stillRetired "first reset"
    stillRetired "second reset"
    ensure (label + ": cleanup ran more than once") (livePersistent () = held)

    // The worker cannot know that the host has released the texture, so nothing changes.
    releaseTexture.Invoke refusedKey |> check "release refused texture"
    ensure (label + ": the refused texture is still live") (livePersistent () = held - 1)
    stillRetired "after the texture is gone"

let run () =
    try
        let sibling = openLane 8u

        retires "malformed frame" 1u (fun () -> send 1u 2u malformed)
        retires "refused command" 2u (fun () -> send 2u 2u unsupported)
        retires "trusted close" 3u (fun () -> reset 3u)

        // Without a refused release, the same failures leave nothing behind.
        let cleanFailure label lane request =
            let session = openLane lane
            send lane 2u request |> fails label
            ensure (label + ": clean failure is not closed") (lanes[int lane].IsClosed)
            disposeAgain label session
            ensure (label + ": clean cleanup reported as failed") (not session.CleanupFailed)
            ensure (label + ": texture was not released") (livePersistent () = 1)
            reset lane |> succeeds (label + ": reset")
            ensure (label + ": lane was not reset") (lanes[int lane].IsUnopened)
        cleanFailure "clean malformed frame" 4u malformed
        cleanFailure "clean refused command" 5u unsupported

        // The sibling still renders, and a trusted reset gives it a new session.
        send 8u 2u (frame (clear 4UL)) |> succeeds "sibling renders"
        reset 8u |> succeeds "sibling reset"
        ensure "Sibling was not reset" (lanes[8].IsUnopened)
        ensure "Sibling cleanup failed" (not sibling.CleanupFailed)
        ensure "Sibling's texture was not released" (livePersistent () = 0)
        ensure "Something asked for the GPU" (not cap.IsValueCreated)
        // The worker opens this one itself. Serials and handles start over.
        send 8u 1u setup |> succeeds "sibling's new session"
        ensure "Sibling has no new session" (lanes[8].IsOpen && cap.IsValueCreated)
    finally
        refuseRelease <- false
        for index in 1 .. GpuWorker.MaxLane do GpuWorker.closeLane lanes index |> ignore

try withRenderer run
finally callbacks.Free()
printfn "PASS: a lane whose cleanup failed is never reset; clean failures and siblings are"
