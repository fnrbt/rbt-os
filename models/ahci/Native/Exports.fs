/// NativeAOT C ABI wrapper (libfakeahci.so) implementing models/ahci/Native/fakeahci.h.
/// Every exported entry point catches all exceptions so managed exceptions never unwind into C.
namespace FakeAhci.Native

#nowarn "9"

open System
open System.Runtime.InteropServices
open System.Text
open Microsoft.FSharp.NativeInterop
open FakeAhci

module private Libc =
    [<DllImport("libc", EntryPoint = "write")>]
    extern nativeint write(int fd, nativeint buf, unativeint count)

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DmaReadFn = delegate of nativeint * uint64 * nativeint * uint64 -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type DmaWriteFn = delegate of nativeint * uint64 * nativeint * uint64 -> int

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type IrqSetLevelFn = delegate of nativeint * int -> unit

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type ClockNowFn = delegate of nativeint -> int64

[<UnmanagedFunctionPointer(CallingConvention.Cdecl)>]
type LogFn = delegate of nativeint * nativeint -> unit

/// Matches `fakeahci_host` in models/ahci/Native/fakeahci.h (x86-64 SysV ABI).
[<Struct; StructLayout(LayoutKind.Sequential)>]
type HostStruct =
    val mutable Opaque: nativeint
    val mutable DmaRead: nativeint
    val mutable DmaWrite: nativeint
    val mutable IrqSetLevel: nativeint
    val mutable ClockNowNs: nativeint
    val mutable Log: nativeint

/// Matches `fakeahci_config` in models/ahci/Native/fakeahci.h.
[<Struct; StructLayout(LayoutKind.Sequential)>]
type ConfigStruct =
    val mutable StructSize: uint32
    val mutable PortCount: uint32
    val mutable CommandSlots: uint32
    val mutable Supports64Bit: uint32
    val mutable BiosOwned: uint32
    val mutable DefaultDiskSectors: uint64
    val mutable SerialPrefix: nativeint
    val mutable Model: nativeint
    val mutable Firmware: nativeint

module private Log =
    let private gate = obj ()

    let stderr (text: string) =
        lock gate (fun () ->
            try
                let b = Encoding.UTF8.GetBytes("[fakeahci] " + text + "\n")
                let h = GCHandle.Alloc(b, GCHandleType.Pinned)
                try
                    let p = h.AddrOfPinnedObject()
                    let mutable off = 0
                    let mutable tries = 0
                    while off < b.Length && tries < 100 do
                        let n = Libc.write(2, p + nativeint off, unativeint (b.Length - off))
                        if n > 0n then off <- off + int n else tries <- tries + 1
                finally
                    h.Free()
            with _ -> ())

[<AllowNullLiteral>]
type NativeInstance(h: HostStruct, cfg: AhciConfig) =
    let opaque = h.Opaque
    let dmaReadFn =
        if h.DmaRead = 0n then failwith "fakeahci_host.dma_read is NULL"
        else Marshal.GetDelegateForFunctionPointer<DmaReadFn> h.DmaRead
    let dmaWriteFn =
        if h.DmaWrite = 0n then failwith "fakeahci_host.dma_write is NULL"
        else Marshal.GetDelegateForFunctionPointer<DmaWriteFn> h.DmaWrite
    let irqSetLevelFn =
        if h.IrqSetLevel = 0n then null
        else Marshal.GetDelegateForFunctionPointer<IrqSetLevelFn> h.IrqSetLevel
    let clockNowFn =
        if h.ClockNowNs = 0n then null
        else Marshal.GetDelegateForFunctionPointer<ClockNowFn> h.ClockNowNs
    let logFn =
        if h.Log = 0n then null
        else Marshal.GetDelegateForFunctionPointer<LogFn> h.Log

    let hostAdapter =
        { new IAhciHost with
            member _.DmaRead(addr, dst, off, len) =
                if len = 0 then true
                elif len < 0 || off < 0 || off + len > dst.Length then false
                else
                    let gh = GCHandle.Alloc(dst, GCHandleType.Pinned)
                    try
                        dmaReadFn.Invoke(opaque, addr, gh.AddrOfPinnedObject() + nativeint off, uint64 len) = 0
                    finally
                        gh.Free()

            member _.DmaWrite(addr, src, off, len) =
                if len = 0 then true
                elif len < 0 || off < 0 || off + len > src.Length then false
                else
                    let gh = GCHandle.Alloc(src, GCHandleType.Pinned)
                    try
                        dmaWriteFn.Invoke(opaque, addr, gh.AddrOfPinnedObject() + nativeint off, uint64 len) = 0
                    finally
                        gh.Free()

            member _.IrqSetLevel(asserted) =
                if not (isNull irqSetLevelFn) then
                    irqSetLevelFn.Invoke(opaque, if asserted then 1 else 0)

            member _.ClockNowNs() =
                if isNull clockNowFn then 0L
                else clockNowFn.Invoke(opaque)

            member _.Log(msg) =
                if isNull logFn then
                    Log.stderr msg
                else
                    let b = Encoding.UTF8.GetBytes(msg + "\000")
                    let gh = GCHandle.Alloc(b, GCHandleType.Pinned)
                    try
                        logFn.Invoke(opaque, gh.AddrOfPinnedObject())
                    finally
                        gh.Free() }

    let ctrl = AhciController(hostAdapter, cfg)

    member _.Controller = ctrl

module Exports =

    let private instanceOf (handle: nativeint) : NativeInstance =
        if handle = 0n then null
        else
            match GCHandle.FromIntPtr(handle).Target with
            | :? NativeInstance as inst -> inst
            | _ -> null

    let inline private guard (name: string) (fallback: 'a) (f: unit -> 'a) : 'a =
        try f ()
        with ex ->
            Log.stderr (name + " failed: " + ex.Message)
            fallback

    let inline private withInstance (name: string) (handle: nativeint) (fallback: 'a) (f: NativeInstance -> 'a) : 'a =
        guard name fallback (fun () ->
            let inst = instanceOf handle
            if isNull inst then fallback else f inst)

    let private strOrDefault (p: nativeint) (fallback: string) =
        if p = 0n then fallback
        else
            let s = Marshal.PtrToStringUTF8 p
            if isNull s then fallback else s

    [<UnmanagedCallersOnly(EntryPoint = "fakeahci_abi_version")>]
    let abiVersion () : uint32 = 1u

    [<UnmanagedCallersOnly(EntryPoint = "fakeahci_create")>]
    let create (hostPtr: nativeint) (cfgPtr: nativeint) : nativeint =
        guard "fakeahci_create" 0n (fun () ->
            if hostPtr = 0n then failwith "host is NULL"
            let hs = NativePtr.read (NativePtr.ofNativeInt<HostStruct> hostPtr)
            let mutable cfg = AhciConfig.Default
            if cfgPtr <> 0n then
                let sz = uint32 (Marshal.ReadInt32(cfgPtr, 0))
                if sz >= uint32 sizeof<ConfigStruct> then
                    let cs = NativePtr.read (NativePtr.ofNativeInt<ConfigStruct> cfgPtr)
                    cfg <-
                        { PortCount = if cs.PortCount = 0u then cfg.PortCount else int cs.PortCount
                          CommandSlots = if cs.CommandSlots = 0u then cfg.CommandSlots else int cs.CommandSlots
                          Supports64Bit = cs.Supports64Bit <> 0u
                          BiosOwnedAtPowerOn = cs.BiosOwned <> 0u
                          DefaultDiskSectors = cs.DefaultDiskSectors
                          DefaultSerialPrefix = strOrDefault cs.SerialPrefix cfg.DefaultSerialPrefix
                          DefaultModel = strOrDefault cs.Model cfg.DefaultModel
                          DefaultFirmware = strOrDefault cs.Firmware cfg.DefaultFirmware }
            let inst = NativeInstance(hs, cfg)
            GCHandle.ToIntPtr(GCHandle.Alloc(inst)))

    [<UnmanagedCallersOnly(EntryPoint = "fakeahci_destroy")>]
    let destroy (handle: nativeint) : unit =
        guard "fakeahci_destroy" () (fun () ->
            if handle <> 0n then
                GCHandle.FromIntPtr(handle).Free())

    [<UnmanagedCallersOnly(EntryPoint = "fakeahci_bar_size")>]
    let barSize (handle: nativeint) : uint64 =
        withInstance "fakeahci_bar_size" handle 0UL (fun inst -> inst.Controller.BarSize)

    [<UnmanagedCallersOnly(EntryPoint = "fakeahci_port_count")>]
    let portCount (handle: nativeint) : uint32 =
        withInstance "fakeahci_port_count" handle 0u (fun inst -> uint32 inst.Controller.PortCount)

    [<UnmanagedCallersOnly(EntryPoint = "fakeahci_reset")>]
    let reset (handle: nativeint) : unit =
        withInstance "fakeahci_reset" handle () (fun inst -> inst.Controller.Reset())

    [<UnmanagedCallersOnly(EntryPoint = "fakeahci_mmio_read32")>]
    let mmioRead32 (handle: nativeint) (offset: uint64) : uint32 =
        withInstance "fakeahci_mmio_read32" handle 0xFFFFFFFFu (fun inst -> inst.Controller.Read32 offset)

    [<UnmanagedCallersOnly(EntryPoint = "fakeahci_mmio_write32")>]
    let mmioWrite32 (handle: nativeint) (offset: uint64) (value: uint32) : unit =
        withInstance "fakeahci_mmio_write32" handle () (fun inst -> inst.Controller.Write32(offset, value))

    [<UnmanagedCallersOnly(EntryPoint = "fakeahci_mmio_read")>]
    let mmioRead (handle: nativeint) (offset: uint64) (buf: nativeint) (len: uint32) : unit =
        withInstance "fakeahci_mmio_read" handle () (fun inst ->
            if buf <> 0n && len > 0u then
                let tmp = Array.zeroCreate<byte> (int len)
                inst.Controller.MmioRead(offset, tmp)
                Marshal.Copy(tmp, 0, buf, int len))

    [<UnmanagedCallersOnly(EntryPoint = "fakeahci_mmio_write")>]
    let mmioWrite (handle: nativeint) (offset: uint64) (buf: nativeint) (len: uint32) : unit =
        withInstance "fakeahci_mmio_write" handle () (fun inst ->
            if buf <> 0n && len > 0u then
                let tmp = Array.zeroCreate<byte> (int len)
                Marshal.Copy(buf, tmp, 0, int len)
                inst.Controller.MmioWrite(offset, tmp))

    [<UnmanagedCallersOnly(EntryPoint = "fakeahci_irq_asserted")>]
    let irqAsserted (handle: nativeint) : int =
        withInstance "fakeahci_irq_asserted" handle 0 (fun inst -> if inst.Controller.IrqAsserted then 1 else 0)

    [<UnmanagedCallersOnly(EntryPoint = "fakeahci_attach_disk")>]
    let attachDisk (handle: nativeint) (port: uint32) (sectorCount: uint64) (serial: nativeint) (model: nativeint) (firmware: nativeint) (wwn: uint64) : int =
        withInstance "fakeahci_attach_disk" handle 0 (fun inst ->
            let s = strOrDefault serial ("RBTSATA" + port.ToString("D4", System.Globalization.CultureInfo.InvariantCulture))
            let m = strOrDefault model AhciConfig.Default.DefaultModel
            let f = strOrDefault firmware AhciConfig.Default.DefaultFirmware
            let disk = SataDisk(sectorCount, s, m, f, wwn)
            if inst.Controller.AttachDisk(int port, disk) then 1 else 0)

    [<UnmanagedCallersOnly(EntryPoint = "fakeahci_detach_disk")>]
    let detachDisk (handle: nativeint) (port: uint32) : int =
        withInstance "fakeahci_detach_disk" handle 0 (fun inst ->
            if inst.Controller.DetachDisk(int port) then 1 else 0)

    [<UnmanagedCallersOnly(EntryPoint = "fakeahci_get_stats")>]
    let getStats (handle: nativeint) (out: nativeint) : int =
        withInstance "fakeahci_get_stats" handle 0 (fun inst ->
            if out = 0n then 0
            else
                let sz = uint32 (Marshal.ReadInt32(out, 0))
                if sz < 64u then 0
                else
                    let st = inst.Controller.Stats
                    Marshal.WriteInt32(out, 4, 0)
                    Marshal.WriteInt64(out, 8, int64 st.CommandsCompleted)
                    Marshal.WriteInt64(out, 16, int64 st.CommandsErrored)
                    Marshal.WriteInt64(out, 24, int64 st.Flushes)
                    Marshal.WriteInt64(out, 32, int64 st.BytesRead)
                    Marshal.WriteInt64(out, 40, int64 st.BytesWritten)
                    Marshal.WriteInt64(out, 48, int64 st.HbaResets)
                    Marshal.WriteInt64(out, 56, int64 st.ComResets)
                    1)
