namespace FakeApple.Native

#nowarn "9"

open System
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop
open FakeApple

[<Struct; StructLayout(LayoutKind.Sequential)>]
type HostStruct =
    val mutable Opaque: nativeint
    val mutable DmaRead: nativeint
    val mutable DmaWrite: nativeint
    val mutable SetCpuIrq: nativeint
    val mutable SetCpuFiq: nativeint
    val mutable UartTx: nativeint
    val mutable PowerOff: nativeint
    val mutable StartCpu: nativeint
    val mutable CurrentCpu: nativeint
    val mutable DiskRead: nativeint
    val mutable DiskWrite: nativeint
    val mutable DiskSize: uint64
    val mutable NumCpus: int32
    val mutable SocProfile: int32

type DmaReadFn    = delegate of nativeint * uint64 * nativeint * uint64 -> int32
type DmaWriteFn   = delegate of nativeint * uint64 * nativeint * uint64 -> int32
type SetCpuIrqFn  = delegate of nativeint * int32 * int32 -> unit
type SetCpuFiqFn  = delegate of nativeint * int32 * int32 -> unit
type UartTxFn     = delegate of nativeint * byte -> unit
type PowerOffFn   = delegate of nativeint * int32 -> unit
type StartCpuFn   = delegate of nativeint * int32 * uint64 -> unit
type CurrentCpuFn = delegate of nativeint -> int32
type DiskReadFn   = delegate of nativeint * uint64 * nativeint * uint64 -> int32
type DiskWriteFn  = delegate of nativeint * uint64 * nativeint * uint64 -> int32

type NativeHost(hs: HostStruct) =
    let opaque = hs.Opaque
    let dmaReadFn    = Marshal.GetDelegateForFunctionPointer<DmaReadFn>(hs.DmaRead)
    let dmaWriteFn   = Marshal.GetDelegateForFunctionPointer<DmaWriteFn>(hs.DmaWrite)
    let setCpuIrqFn  = Marshal.GetDelegateForFunctionPointer<SetCpuIrqFn>(hs.SetCpuIrq)
    let setCpuFiqFn  = Marshal.GetDelegateForFunctionPointer<SetCpuFiqFn>(hs.SetCpuFiq)
    let uartTxFn     = Marshal.GetDelegateForFunctionPointer<UartTxFn>(hs.UartTx)
    let powerOffFn   = Marshal.GetDelegateForFunctionPointer<PowerOffFn>(hs.PowerOff)
    let startCpuFn   = Marshal.GetDelegateForFunctionPointer<StartCpuFn>(hs.StartCpu)
    let currentCpuFn = Marshal.GetDelegateForFunctionPointer<CurrentCpuFn>(hs.CurrentCpu)
    let diskReadFn   = Marshal.GetDelegateForFunctionPointer<DiskReadFn>(hs.DiskRead)
    let diskWriteFn  = Marshal.GetDelegateForFunctionPointer<DiskWriteFn>(hs.DiskWrite)

    let mutable model : AppleSocModel = Unchecked.defaultof<_>

    interface IHost with
        member _.DmaRead(paddr, buf, offset, len) =
            if len <= 0 then true
            else
                use p = fixed &buf.[offset]
                dmaReadFn.Invoke(opaque, paddr, NativePtr.toNativeInt p, uint64 len) = 0

        member _.DmaWrite(paddr, buf, offset, len) =
            if len <= 0 then true
            else
                use p = fixed &buf.[offset]
                dmaWriteFn.Invoke(opaque, paddr, NativePtr.toNativeInt p, uint64 len) = 0

        member _.SetCpuIrq(cpu, level) =
            setCpuIrqFn.Invoke(opaque, cpu, if level then 1 else 0)

        member _.SetCpuFiq(cpu, level) =
            setCpuFiqFn.Invoke(opaque, cpu, if level then 1 else 0)

        member _.UartTx(ch) =
            uartTxFn.Invoke(opaque, ch)

        member _.PowerOff(isReboot) =
            powerOffFn.Invoke(opaque, if isReboot then 1 else 0)

        member _.StartCpu(cpu, rvbar) =
            startCpuFn.Invoke(opaque, cpu, rvbar)

        member _.CurrentCpu() =
            currentCpuFn.Invoke(opaque)

        member _.DiskRead(offset, buf, len) =
            if len <= 0 then true
            else
                use p = fixed &buf.[0]
                diskReadFn.Invoke(opaque, offset, NativePtr.toNativeInt p, uint64 len) = 0

        member _.DiskWrite(offset, buf, len) =
            if len <= 0 then true
            else
                use p = fixed &buf.[0]
                diskWriteFn.Invoke(opaque, offset, NativePtr.toNativeInt p, uint64 len) = 0

        member _.DiskSize = hs.DiskSize
        member _.NumCpus = hs.NumCpus
        member _.Profile = if hs.SocProfile = 1 then SocProfile.M2_T8112 else SocProfile.M1_T8103

    member this.Init() =
        model <- AppleSocModel(this)

    member _.Model = model
