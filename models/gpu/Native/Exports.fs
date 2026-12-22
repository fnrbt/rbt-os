/// The C ABI of fakegpu_model.h.  Every entry point catches all exceptions
/// (logged to stderr with the [vfio-fakegpu] prefix) and returns a neutral
/// value, so a model bug never unwinds into QEMU.
module FakeGpu.Native.Exports

#nowarn "9"

open System
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop

[<Literal>]
let AbiVersion = 1u

let private host (m: nativeint) : NativeHost =
    if m = 0n then null
    else
        match GCHandle.FromIntPtr(m).Target with
        | :? NativeHost as h -> h
        | _ -> null

let inline private guard (name: string) (fallback: 'a) (f: unit -> 'a) : 'a =
    try f ()
    with ex ->
        Log.line (name + " failed: " + ex.ToString())
        fallback

let inline private withHost (name: string) (m: nativeint) (fallback: 'a) (f: NativeHost -> 'a) : 'a =
    guard name fallback (fun () ->
        let h = host m
        if isNull h then
            Log.line (name + ": invalid handle")
            fallback
        else f h)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_abi_version")>]
let abiVersion () : uint32 = AbiVersion

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_create")>]
let create (hostPtr: nativeint) (argc: int) (argv: nativeint) : nativeint =
    guard "fakegpu_create" 0n (fun () ->
        if hostPtr = 0n then failwith "host is NULL"
        let hs = NativePtr.read (NativePtr.ofNativeInt<HostStruct> hostPtr)
        let args =
            [| for i in 0 .. argc - 1 ->
                 let p = Marshal.ReadIntPtr(argv, i * IntPtr.Size)
                 if p = 0n then "" else Marshal.PtrToStringUTF8 p |]
        let h = NativeHost(HostFns hs, args)
        GCHandle.ToIntPtr(GCHandle.Alloc(h)))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_destroy")>]
let destroy (m: nativeint) : unit =
    guard "fakegpu_destroy" () (fun () ->
        if m <> 0n then
            let gh = GCHandle.FromIntPtr m
            try
                match gh.Target with
                | :? NativeHost as h -> h.Destroy()
                | _ -> ()
            finally gh.Free())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_vendor_id")>]
let vendorId (m: nativeint) : uint16 = withHost "fakegpu_vendor_id" m 0us (fun h -> h.Model.VendorId)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_device_id")>]
let deviceId (m: nativeint) : uint16 = withHost "fakegpu_device_id" m 0us (fun h -> h.Model.DeviceId)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_class_code")>]
let classCode (m: nativeint) : uint32 =
    withHost "fakegpu_class_code" m 0u (fun h -> h.Model.ClassCode &&& 0xFFFFFFu)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_count")>]
let barCount (m: nativeint) : int = withHost "fakegpu_bar_count" m 0 (fun h -> h.Bars.Length)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_info")>]
let barInfo (m: nativeint) (i: int) (out: nativeint) : unit =
    withHost "fakegpu_bar_info" m () (fun h ->
        if out <> 0n then
            let mutable s = BarStruct()
            if i >= 0 && i < h.Bars.Length then
                let b = h.Bars.[i]
                s.Index <- uint32 b.Index
                s.Is64 <- (if b.Is64 then 1u else 0u)
                s.Prefetch <- (if b.Prefetchable then 1u else 0u)
                if h.BarIsIo b.Index then
                    s.Flags <- 1u
                    s.Is64 <- 0u
                    s.Prefetch <- 0u
                s.Size <- b.Size
            NativePtr.write (NativePtr.ofNativeInt<BarStruct> out) s)

/// fsc_pci_caps: the default GPU layout (MSI at 0x80, one 64-bit vector,
/// INTA#) plus the model's capabilities from 0xD0 (PCI Power Management).
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_pci_caps")>]
let pciCaps (m: nativeint) (c: nativeint) : int =
    withHost "fakegpu_pci_caps" m 0 (fun h ->
      if h.IsDgfx then
        // DG2: host MSI at 0xAC ([LSPCI] 56a5), 64-bit, per-vector mask;
        // the model's chain (vendor 0x40 -> PCIe 0x70 -> PM 0xD0) follows.
        Marshal.WriteInt32(c, 4, 1)                 // FSC_CAP_MSI
        Marshal.WriteByte(c, 8, byte h.MsiCapOff)   // msi_off
        Marshal.WriteByte(c, 9, 1uy)                // msi_vectors
        Marshal.WriteByte(c, 10, 1uy)               // msi_64bit
        Marshal.WriteByte(c, 11, 1uy)               // msi_maskable
        Marshal.WriteByte(c, 15, byte FakeGpu.Dg2.CapHead)  // model_cap_head
        Marshal.WriteByte(c, 18, 1uy)               // INTA#
        1
      else
        Marshal.WriteInt32(c, 4, 1)                 // FSC_CAP_MSI
        Marshal.WriteByte(c, 8, 0x80uy)             // msi_off
        Marshal.WriteByte(c, 9, 1uy)                // msi_vectors
        Marshal.WriteByte(c, 10, 1uy)               // msi_64bit
        Marshal.WriteByte(c, 11, 0uy)               // msi_maskable
        Marshal.WriteByte(c, 15, 0xD0uy)            // model_cap_head
        Marshal.WriteByte(c, 18, 1uy)               // INTA#
        1)

/// Optional ABI-1 addition (track Q's package C-state MSRs): the deepest
/// package C-state the GPU allows now: 0, 8 (display DC5) or 10 (DC6/DC9/D3).
/// Called from vCPU-synchronous points under the BQL.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_pkg_cstate_limit")>]
let pkgCstateLimit (m: nativeint) : int =
    withHost "fakegpu_pkg_cstate_limit" m 0 (fun h ->
        match h.Model with
        | :? FakeGpu.IntelGpuModel as im -> im.PkgCstateLimit()
        | _ -> 0)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_read")>]
let configRead (m: nativeint) (off: uint32) (len: uint32) (value: nativeint) : int =
    withHost "fakegpu_config_read" m 0 (fun h ->
        if len < 1u || len > 4u || off >= 4096u then 0
        else
            match h.ConfigRead(int off, int len) with
            | ValueSome v ->
                if value <> 0n then NativePtr.write (NativePtr.ofNativeInt<uint32> value) v
                1
            | ValueNone -> 0)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_config_write")>]
let configWrite (m: nativeint) (off: uint32) (len: uint32) (value: uint32) : unit =
    withHost "fakegpu_config_write" m () (fun h ->
        if len >= 1u && len <= 4u && off + len <= 4096u then h.ConfigWrite(int off, int len, value))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_read")>]
let barRead (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_bar_read" m () (fun h ->
        if buf <> 0n && len > 0u then h.BarRead(bar, off, buf, int len))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_bar_write")>]
let barWrite (m: nativeint) (bar: int) (off: uint64) (buf: nativeint) (len: uint32) : unit =
    withHost "fakegpu_bar_write" m () (fun h ->
        if buf <> 0n && len > 0u then h.BarWrite(bar, off, buf, int len))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_reset")>]
let reset (m: nativeint) : unit = withHost "fakegpu_reset" m () (fun h -> h.Reset())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_start")>]
let start (m: nativeint) : unit = withHost "fakegpu_start" m () (fun h -> h.Start())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_stop")>]
let stop (m: nativeint) : unit = withHost "fakegpu_stop" m () (fun h -> h.Stop())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_on_timer")>]
let onTimer (m: nativeint) : unit = withHost "fakegpu_on_timer" m () (fun h -> h.OnTimer())

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_passed")>]
let passed (m: nativeint) : int = withHost "fakegpu_passed" m 0 (fun h -> if h.Passed then 1 else 0)

/// Optional ABI-1 addition (hosts resolve it with dlsym): the stolen-memory
/// range, for the host to mark E820_RESERVED.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_stolen_range")>]
let stolenRange (m: nativeint) (basePtr: nativeint) (sizePtr: nativeint) : int =
    withHost "fakegpu_stolen_range" m 0 (fun h ->
        let (b, size) = h.Stolen
        if size = 0UL then 0
        else
            if basePtr <> 0n then NativePtr.write (NativePtr.ofNativeInt<uint64> basePtr) b
            if sizePtr <> 0n then NativePtr.write (NativePtr.ofNativeInt<uint64> sizePtr) size
            1)

/// GFX_FLSH_CNTL_GEN6 (i915_reg.h): written after GGTT PTE updates.
[<Literal>]
let private GfxFlshCntl = 0x101008UL

/// Optional ABI-1 addition: aperture layout for the host's RAM-alias fast
/// path.  out = fakegpu_aperture { ap_bar, pte_bar, flush_bar, pad; pte_off, flush_off }.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aperture_info")>]
let apertureInfo (m: nativeint) (out: nativeint) : int =
    withHost "fakegpu_aperture_info" m 0 (fun h ->
        if not h.HasAperture || out = 0n then 0
        else
            Marshal.WriteInt32(out, 0, 2)    // ap_bar
            Marshal.WriteInt32(out, 4, 0)    // pte_bar
            Marshal.WriteInt32(out, 8, 0)    // flush_bar
            Marshal.WriteInt32(out, 12, 0)
            Marshal.WriteInt64(out, 16, int64 FakeGpu.Regs.I915_GGTT_BASE)
            Marshal.WriteInt64(out, 24, int64 GfxFlshCntl)
            1)

/// Optional ABI-1 addition: a BAR range (fence registers) whose writes change
/// the aperture layout like PTE writes do.  out = { u32 bar, u32 pad, u64 off, u64 len }.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aperture_watch")>]
let apertureWatch (m: nativeint) (out: nativeint) : int =
    withHost "fakegpu_aperture_watch" m 0 (fun h ->
        if not h.HasAperture || out = 0n then 0
        else
            Marshal.WriteInt32(out, 0, 0)
            Marshal.WriteInt32(out, 4, 0)
            Marshal.WriteInt64(out, 8, int64 FakeGpu.Aperture.FENCE_BASE)
            Marshal.WriteInt64(out, 16, int64 (8 * FakeGpu.Aperture.FENCE_COUNT))
            1)

/// Optional ABI-1 addition: enumerate aperture runs; returns their number.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_aperture_runs")>]
let apertureRuns (m: nativeint) (cb: nativeint) (ctx: nativeint) : int =
    withHost "fakegpu_aperture_runs" m 0 (fun h ->
        let runs = h.ApertureRuns()
        if cb <> 0n then
            let f = Marshal.GetDelegateForFunctionPointer<FakeGpu.Native.ApertureRunFn> cb
            for struct (off, phys, len) in runs do f.Invoke(ctx, off, phys, len)
        runs.Length)

/// Optional ABI-1 addition: PCI revision ID (--revision, default 0x0C).
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_revision")>]
let revision (m: nativeint) : byte = withHost "fakegpu_revision" m 1uy (fun h -> h.Revision)

/// Optional ABI addition (draft 5): runtime control from the host (QEMU QOM
/// property "ctl" / QMP qom-set), same command syntax as --ctl-file (see
/// Core/Control.fs: unplug, plug [KIND:MODE], replug, edid, irq-hpd,
/// link-loss, knobs, status).  Called under the BQL, never re-entrantly.
/// Returns 0 when the command was accepted, 1 when it was rejected (the
/// model log carries "ctl #N <cmd> -> error <why>").
/// Display audio as the HDA codec sees it, for transcoder `trans` (0..3 =
/// A..D): *flags bit0 presence detect, bit1 ELD valid, bit2 audio output
/// enabled (HSW_AUD_PIN_ELD_CP_VLD), 15:8 ELD length in dwords, 23:16 the DDI
/// port (enum port) the transcoder drives, 0xFF none.  Copies up to eld_max
/// ELD bytes; returns the ELD byte count (0 when not valid), -1 for a bad
/// transcoder.  Called under the BQL.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_audio_pin")>]
let audioPin (m: nativeint) (trans: int) (flags: nativeint) (eld: nativeint) (eldMax: int) : int =
    withHost "fakegpu_audio_pin" m -1 (fun h ->
        match h.Model with
        | :? FakeGpu.IntelGpuModel as im when trans >= 0 && trans < 4 ->
            let f, data = im.AudioPin trans
            if flags <> 0n then Marshal.WriteInt32(flags, int f)
            let n = if eld = 0n then 0 else min data.Length (max 0 eldMax)
            if n > 0 then Marshal.Copy(data, 0, eld, n)
            data.Length
        | _ -> -1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_control")>]
let control (m: nativeint) (cmd: nativeint) : int =
    withHost "fakegpu_control" m 1 (fun h ->
        if cmd = 0n then 1
        else
            let s = Marshal.PtrToStringUTF8 cmd
            match h.Model with
            | :? FakeGpu.IntelGpuModel as im -> if (im.Control s).StartsWith "ok" then 0 else 1
            | _ -> 1)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_attach_host_ext")>]
let attachHostExt (m: nativeint) (ext: nativeint) : unit =
    withHost "attach_host_ext" m () (fun h -> if ext <> 0n then h.AttachExt ext)

/// Draft 9: local memory.  fakegpu_lmem_desc { size u32; bar u32;
/// lmem_size u64; bar_size u64; rebar_sizes u64; rebar_off u16; pad[3] }.
[<UnmanagedCallersOnly(EntryPoint = "fakegpu_lmem_info")>]
let lmemInfo (m: nativeint) (out: nativeint) : int =
    withHost "lmem_info" m 0 (fun h ->
        match h.LmemInfo with
        | Some(struct (bar, lmem, barSize, sizes, rebarOff)) when out <> 0n && Marshal.ReadInt32(out, 0) >= 40 ->
            Marshal.WriteInt32(out, 4, bar)
            Marshal.WriteInt64(out, 8, int64 lmem)
            Marshal.WriteInt64(out, 16, int64 barSize)
            Marshal.WriteInt64(out, 24, int64 sizes)
            Marshal.WriteInt16(out, 32, int16 rebarOff)
            1
        | _ -> 0)

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_lmem_attach")>]
let lmemAttach (m: nativeint) (ptr: nativeint) (size: uint64) : unit =
    withHost "lmem_attach" m () (fun h -> if ptr <> 0n then h.LmemAttach(ptr, size))

[<UnmanagedCallersOnly(EntryPoint = "fakegpu_lmem_bar_resized")>]
let lmemBarResized (m: nativeint) (bar: uint32) (size: uint64) : unit =
    withHost "lmem_bar_resized" m () (fun h -> h.LmemBarResized(int bar, size))
