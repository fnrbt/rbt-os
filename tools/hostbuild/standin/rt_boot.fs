// STAND-IN for os/rt_boot.fs on the host: what the loader handed over, as scalar accessors (RB7.9 names).
// The host machine: one conventional RAM region, no GOP, no ACPI, one CPU.
[<AutoOpen>]
module RtBoot

[<Struct>] type MemDesc = private { Type: int; Phys: PAddr; Pages: int64; Attr: int64 }
let private map = [| { Type = 7; Phys = 0x100000L<paddr>; Pages = 0x10000L; Attr = 0xFL } |]
let bootMemDescCount () = map.Length
let bootMemDescType (i: int) = map[i].Type
let bootMemDescPhys (i: int) = map[i].Phys
let bootMemDescPages (i: int) = map[i].Pages
let bootMemDescAttr (i: int) = map[i].Attr
let bootMemDesc (i: int) : MemDesc = map[i]
let bootHeapWindow () : PAddr = 0L<paddr>
let bootHeapWindowBytes () : int64<bytes> = 0L<bytes>
let bootImageBase () : PAddr = 0L<paddr>
let bootImageBytes () : int64<bytes> = 0L<bytes>
let bootStackLo () : PAddr = 0L<paddr>
let bootStackHi () : PAddr = 0L<paddr>
let bootGopFb () : PAddr = 0L<paddr>
let bootGopStride () : int<bytes> = 0<bytes>
let bootGopW () : int<px> = 0<px>
let bootGopH () : int<px> = 0<px>
let bootRsdp () : PAddr = 0L<paddr>
// The host is a .NET process, not a native guest: there is no boot page, so every handoff value is absent.
let bootNative () : bool = false
let bootFirmwareAvailable () : bool = false
let bootNativeTscHz () : int64 = 0L
let bootNativeLink () : KPtr = kptrNull
let bootNativeLinkBytes () : int<bytes> = 0<bytes>
let bootNativeGeneration () : int64 = 0L
let bootNativeNotesDigest () : byte[] = [||]
let bootNativeCompositorDigest () : byte[] = [||]
let bootNativeCatalogDigest () : byte[] = [||]
let bootNativeViewport (): int64 = 0L
/// Never "" here ("" means a valid handoff): os/rt_boot.fs reports the same fault without a boot page.
let bootNativeFault () : string = "[RBT-NATIVE] bad boot page"
let bootCpuCount () = 1
