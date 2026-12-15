module Gpu.GpuTarget

// Unified target abstraction across backends.
//
// The F# user writes a quotation kernel once; this module compiles it for
// whichever GPU shows up on PCI. Three targets cover the cases we care
// about:
//
//   - SpirV    : Vulkan compute bytecode. Runs on any virtio-gpu+virgl
//                guest (the QEMU paravirtualised path), and on any real
//                Vulkan-capable GPU when fsc gains a real Vulkan driver.
//   - AmdGcn3  : Polaris (gfx803) machine code. Runs on our software
//                emulator (`AmdEmu`), our FSCP fake-GPU backend, or
//                real Polaris silicon via `amdgpu_cs` once a driver
//                exists.
//   - IntelGen12 : Xe-LP (Gfx12.0) SIMD16 machine code, Mesa brw thread ABI
//                (see IntelBackend). Runs on Gpu.Intel.Gen12Emu.
//
// The dispatch / submission side of the story (queue setup, ioctl
// invocations) lives in fsc's driver layer. This module owns only the
// compilation step: quotation → bytes.

open Gpu.Ir

[<RequireQualifiedAccess>]
type Target =
    | AmdGcn3
    | IntelGen12
    | SpirV

/// Compile an IR kernel for the given target. Bytes are returned as
/// uint32[] so they can be DMA'd to GPU memory in word-sized chunks.
let compile (target: Target) (k: Kernel) : Result<uint32 [], string> =
    match target with
    | Target.AmdGcn3    -> AmdBackend.lowerKernelBytes k
    | Target.SpirV      -> SpirV.emit k
    | Target.IntelGen12 -> IntelBackend.lowerKernelWords k

/// Compile straight from an F# expression quotation. Frontend → IR → CSE →
/// target lowering.
let compileQuotation
        (target: Target)
        (name: string)
        (localSize: int * int * int)
        (expr: Microsoft.FSharp.Quotations.Expr)
        : Result<uint32 [], string> =
    try
        let k = Quotation.Compile.kernel name localSize expr
        let k = Ir.Optimize.cse k
        compile target k
    with ex ->
        Error (sprintf "compileQuotation: %s" ex.Message)

/// Decide which target to use for the GPU currently visible on PCI. The
/// rule is simple: vendor 0x1002 → AmdGcn3 (we present Polaris); vendor
/// 0x8086 with a display class → IntelGen12; vendor 0x1AF4 → SpirV via
/// virtio-gpu+virgl; otherwise default to SpirV.
///
/// Used at fsc boot time to pick the right backend for kernels compiled at
/// runtime. The PCI scan uses `/sys/bus/pci/devices/*/{vendor,device,class}`,
/// so it works in any Linux guest including our fsc-amd QEMU harness.
let detectTarget () : Target =
    try
        let devices = System.IO.Directory.GetDirectories("/sys/bus/pci/devices")
        let readField (d: string) (f: string) : string option =
            let p = System.IO.Path.Combine(d, f)
            if System.IO.File.Exists p
            then Some ((System.IO.File.ReadAllText p).Trim())
            else None
        let findOne (predicate: string -> string -> string -> bool) =
            devices |> Array.tryPick (fun d ->
                match readField d "vendor", readField d "device", readField d "class" with
                | Some v, Some dv, Some c when predicate v dv c -> Some (v, dv, c)
                | _ -> None)
        let isDisplayClass (c: string) =
            // class is "0xCCSSPP" where CC=0x03 means display controller.
            c.StartsWith "0x03"
        let isAmd v _ c     = v = "0x1002" && isDisplayClass c
        let isIntel v _ c   = v = "0x8086" && isDisplayClass c
        let isVirtio v _ _  = v = "0x1af4"
        if (findOne isAmd).IsSome then Target.AmdGcn3
        elif (findOne isIntel).IsSome then Target.IntelGen12
        elif (findOne isVirtio).IsSome then Target.SpirV
        else Target.SpirV       // default: portable
    with _ ->
        Target.SpirV            // /sys not mounted (probably not on Linux)
