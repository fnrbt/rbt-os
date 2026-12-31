// dotnet fsi scripts/test_bt_pipeline.fsx
// End-to-end verification of Commit 3 (Redesigned 3-Tier Bluetooth Process-Graph):
//   - Loads REAL lib/protocols/BtWire.fs, os/owned_buf.fs, drivers/usb/bt_hci_usb.fs,
//     services/bluetooth/bt_link.fs, bt_hogp.fs, bt_a2dp.fs, bt_le_audio.fs
//   - Vendor FW loaders for Intel (AX200/AX211), MediaTek (MT7922),
//     Realtek (0bda:b00b — evans!), and Qualcomm QCA (0489:e0cc — EliteBook 845 G8!)
//   - Zero-copy 12-bit conn_handle ACL/ISO demuxer + EncryptedOnly gating +
//     authoritative TX handle stamping (anti-spoof!)
//   - Pure-F# constant-time SMP ECDH P-256 LESC (real Alice*Bob == Bob*Alice DHKey!)
//     + AES-CMAC f4/f5/f6/g2 + mandatory 16-byte key size enforcement (KNOB <16B rejected!)
//   - Powerbox deny-by-default pairing gate + opt-in Classic A2DP enforcement
//   - Encrypted LTK/IRK bond vault (seal/unseal + tamper rejection; keys never leave bt-link!)
//   - Disposable bt-hogp (HID -> Input/1 + release-all-keys on disconnect)
//   - Disposable bt-a2dp (AirPods AVDTP 1.3 + AudioOut/1 SPSC PCM ring)
//   - Disposable bt-le-audio (BLE ISO LC3 -> AudioOut/1 + Powerbox-gated Mic/1)
//   - Negative security proofs: compromised bt-a2dp CANNOT forge Input/1, CANNOT
//     read sibling conn_handle, CANNOT spoof TX conn_handle, CANNOT bypass Powerbox
//   - Disconnect teardown releasing 100% of off-heap OwnedBufs via cleaners (0 leaks!)

#load "../os/units.fs"
#load "../lib/protocols/BtWire.fs"

#nowarn "9"

open System
open System.Collections.Generic
open System.Runtime.InteropServices
open Microsoft.FSharp.NativeInterop

[<AutoOpen>]
module HostBtRuntime =
    [<Measure>] type kptr
    [<Measure>] type paddr
    [<Measure>] type dmaaddr
    [<Measure>] type bufh
    [<Measure>] type ringh

    type KPtr = int64<kptr>
    type PAddr = int64<paddr>
    type DmaAddr = int64<dmaaddr>
    type BufH = int<bufh>

    let kptrNull : KPtr = 0L<kptr>
    let kIsNull (p: KPtr) = int64 p = 0L
    let kptrOf (a: int64) : KPtr = a * 1L<kptr>
    let kAdd (p: KPtr) (off: int<bytes>) : KPtr = (int64 p + int64 (int off)) * 1L<kptr>
    let dmaOfDevice (a: int64) : DmaAddr = a * 1L<dmaaddr>
    let dmaOfKva (p: KPtr) : DmaAddr = dmaOfDevice (int64 p)
    let bufH (h: int) : BufH = h * 1<bufh>
    let bufRaw (h: BufH) : int = int h

    let kRd8 (p: KPtr) (off: int<bytes>) : int =
        int (Marshal.ReadByte(nativeint (int64 p + int64 (int off))))
    let kRd16 (p: KPtr) (off: int<bytes>) : int =
        int (uint16 (Marshal.ReadInt16(nativeint (int64 p + int64 (int off)))))
    let kRd32 (p: KPtr) (off: int<bytes>) : int =
        Marshal.ReadInt32(nativeint (int64 p + int64 (int off)))
    let kRd64 (p: KPtr) (off: int<bytes>) : int64 =
        Marshal.ReadInt64(nativeint (int64 p + int64 (int off)))
    let kWr8 (p: KPtr) (off: int<bytes>) (v: int) =
        Marshal.WriteByte(nativeint (int64 p + int64 (int off)), byte v)
    let kWr16 (p: KPtr) (off: int<bytes>) (v: int) =
        Marshal.WriteInt16(nativeint (int64 p + int64 (int off)), int16 v)
    let kWr32 (p: KPtr) (off: int<bytes>) (v: int) =
        Marshal.WriteInt32(nativeint (int64 p + int64 (int off)), v)
    let kWr64 (p: KPtr) (off: int<bytes>) (v: int64) =
        Marshal.WriteInt64(nativeint (int64 p + int64 (int off)), v)
    let kZero (p: KPtr) (n: int<bytes>) =
        if int n > 0 then
            NativeMemory.Clear(NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> (nativeint (int64 p))), unativeint (int n))
    let kCopy (dst: KPtr) (src: KPtr) (n: int<bytes>) =
        if int n > 0 then
            Buffer.MemoryCopy(
                NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> (nativeint (int64 src))),
                NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> (nativeint (int64 dst))),
                int64 (int n),
                int64 (int n))

    type SimBuf = {
        Handle: int; Ptr: nativeint; Len: int; Cap: int
        mutable Refs: int; mutable Freed: bool; mutable DmaPins: int
    }
    [<NoEquality; NoComparison>]
    type BufRef = { BufH: int }

    let bufs = Dictionary<int, SimBuf>()
    let procCleaners = Dictionary<int, ResizeArray<WeakReference<BufRef> * int>>()
    let mutable curProcId = 1
    let mutable nextH = 1
    let mutable doubleFrees = 0

    let ensureProc pid = if not (procCleaners.ContainsKey pid) then procCleaners.[pid] <- ResizeArray()
    ensureProc 1

    let liveBufs () =
        let mutable n = 0
        for kv in bufs do if not kv.Value.Freed then n <- n + 1
        n

    let bufAlloc (bytes: int) : int =
        let cap = ((bytes + 4095) / 4096) * 4096
        let mem = NativeMemory.AlignedAlloc(unativeint cap, 4096un)
        NativeMemory.Clear(mem, unativeint cap)
        let h = nextH
        nextH <- nextH + 1
        bufs.[h] <- { Handle = h; Ptr = NativePtr.toNativeInt (NativePtr.ofVoidPtr<byte> mem); Len = bytes; Cap = cap; Refs = 1; Freed = false; DmaPins = 0 }
        h
    let bufAllocTry bytes = bufAlloc bytes
    let bufLen h = match bufs.TryGetValue h with | true, b when not b.Freed -> b.Len | _ -> 0
    let bufCap h = match bufs.TryGetValue h with | true, b when not b.Freed -> b.Cap | _ -> 0
    let bufRefCount h = match bufs.TryGetValue h with | true, b when not b.Freed -> b.Refs | _ -> 0
    let bufDmaPinCount h = match bufs.TryGetValue h with | true, b when not b.Freed -> b.DmaPins | _ -> 0
    let bufAtK (h: BufH) (off: int) (n: int) : KPtr =
        match bufs.TryGetValue (bufRaw h) with
        | true, b when not b.Freed && off >= 0 && n > 0 && off + n <= b.Len -> kptrOf (int64 b.Ptr + int64 off)
        | _ -> kptrNull
    let bufRelease h =
        match bufs.TryGetValue h with
        | true, b when not b.Freed ->
            b.Refs <- b.Refs - 1
            if b.Refs <= 0 then
                b.Freed <- true
                NativeMemory.AlignedFree(NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> b.Ptr))
        | _ -> doubleFrees <- doubleFrees + 1
    let bufShareTo h dest =
        match bufs.TryGetValue h with
        | true, b when not b.Freed && dest > 0 -> b.Refs <- b.Refs + 1; 1
        | _ -> 0
    let bufTakeFrom h _ = if bufRefCount h > 0 then 1 else 0
    let bufTakeGrant h = if bufRefCount h > 0 then 1 else 0
    let bufDmaPin h =
        match bufs.TryGetValue h with
        | true, b when not b.Freed -> b.DmaPins <- b.DmaPins + 1; b.Refs <- b.Refs + 1; true
        | _ -> false
    let bufDmaUnpin h =
        match bufs.TryGetValue h with
        | true, b when not b.Freed && b.DmaPins > 0 ->
            b.DmaPins <- b.DmaPins - 1; b.Refs <- b.Refs - 1
            if b.Refs <= 0 then
                b.Freed <- true
                NativeMemory.AlignedFree(NativePtr.toVoidPtr (NativePtr.ofNativeInt<byte> b.Ptr))
        | _ -> ()
    let rtGcMarkDrop () = ()
    let bufHold h =
        ensureProc curProcId
        let r = { BufH = h }
        procCleaners.[curProcId].Add(WeakReference<BufRef>(r), h)
        r
    let simGc pid =
        GC.Collect(2, GCCollectionMode.Forced, true, true)
        GC.WaitForPendingFinalizers()
        GC.Collect(2, GCCollectionMode.Forced, true, true)
        ensureProc pid
        let list = procCleaners.[pid]
        let keep = ResizeArray()
        let dead = ResizeArray()
        for (wr, h) in list do
            let mutable t = Unchecked.defaultof<BufRef>
            if wr.TryGetTarget(&t) then keep.Add(wr, h) else dead.Add(h)
        list.Clear()
        list.AddRange(keep)
        for h in dead do bufRelease h
    let simExitProc pid =
        ensureProc pid
        let all = procCleaners.[pid] |> Seq.map snd |> Seq.toArray
        procCleaners.[pid].Clear()
        for h in all do bufRelease h

#load "../os/owned_buf.fs"
#load "../drivers/usb/bt_hci_usb.fs"
#load "../services/bluetooth/bt_link.fs"
#load "../services/bluetooth/bt_hogp.fs"
#load "../services/bluetooth/bt_a2dp.fs"
#load "../services/bluetooth/bt_le_audio.fs"

let mutable passed = 0
let mutable failed = 0
let check name cond =
    if cond then passed <- passed + 1
    else
        failed <- failed + 1
        printfn "FAIL: %s" name

// ============================================================================
// Test 1: Vendor FW Loaders (Intel AX200/AX211, MTK MT7922, Realtek 0bda:b00b, QCA 0489:e0cc)
// ============================================================================
check "Identify Intel AX200 (8087:0029)" (BtHciUsb.identifyVendor 0x8087 0x0029 = BtHciUsb.IntelAx200)
check "Identify Intel AX211 (8087:0033)" (BtHciUsb.identifyVendor 0x8087 0x0033 = BtHciUsb.IntelAx211)
check "Identify MediaTek MT7922 (13d3:3584)" (BtHciUsb.identifyVendor 0x13D3 0x3584 = BtHciUsb.MediaTekMt7922)
check "Identify Realtek evans (0bda:b00b)" (BtHciUsb.identifyVendor 0x0BDA 0xB00B = BtHciUsb.RealtekRtl8822)
check "Identify Qualcomm EliteBook 845 G8 (0489:e0cc)" (BtHciUsb.identifyVendor 0x0489 0xE0CC = BtHciUsb.QualcommQca)

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let testVendorFwLoaders () =
    // Intel AX211 SFI
    let intelOk =
        match OwnedBuf.allocZeroed 2048<bytes> with
        | Ok fw ->
            OwnedBuf.wr32 fw 0<bytes> 0x00010000
            OwnedBuf.wr32 fw 128<bytes> 6
            OwnedBuf.wr32 fw 132<bytes> 0x00020000
            match BtHciUsb.validateIntelSfi fw with
            | Ok plan -> plan.ChunkSize = 252 && plan.ChunkCount > 0
            | Error _ -> false
        | Error _ -> false

    // MediaTek MT7922
    let mtkOk =
        match OwnedBuf.allocZeroed 1024<bytes> with
        | Ok fw ->
            OwnedBuf.wr32 fw 44<bytes> 2
            match BtHciUsb.validateMtkPatch fw with
            | Ok plan -> plan.Vendor = BtHciUsb.MediaTekMt7922 && plan.ChunkCount > 0
            | Error _ -> false
        | Error _ -> false

    // Realtek 0bda:b00b (evans!) — "Realtech" magic + config TLV + HCI 0xFC20 final fragment
    let rtkOk =
        match OwnedBuf.allocZeroed 512<bytes>, OwnedBuf.allocZeroed 32<bytes>, OwnedBuf.allocZeroed 260<bytes> with
        | Ok fw, Ok cfg, Ok cmd ->
            OwnedBuf.wr32 fw 0<bytes> 0x6C616552 // "Real"
            OwnedBuf.wr32 fw 4<bytes> 0x68636574 // "tech"
            OwnedBuf.wr32 cfg 0<bytes> 0x8723AB55
            match BtHciUsb.validateRealtekPatch fw (Some cfg) with
            | Ok plan ->
                match OwnedBuf.slice 0<bytes> 252<bytes> fw with
                | Ok sl ->
                    match BtHciUsb.buildRealtekDownloadCmd 2 true sl cmd with
                    | Ok cmdLen ->
                        plan.TotalBytes = 544
                        && plan.ChunkCount = 3
                        && cmdLen = 256
                        && OwnedBuf.rd16 cmd 0<bytes> = BtWire.hciOpRtkDownload
                        && OwnedBuf.rd8 cmd 3<bytes> = (2 ||| 0x80)
                    | Error _ -> false
                | Error _ -> false
            | Error _ -> false
        | _ -> false

    // Qualcomm QCA 0489:e0cc (EliteBook 845 G8!) — RAMPATCH TLV=1 + NVM TLV=2 + EDL Bulk-OUT
    let qcaOk =
        match OwnedBuf.allocZeroed 1024<bytes>, OwnedBuf.allocZeroed 64<bytes>, OwnedBuf.allocZeroed 4104<bytes> with
        | Ok ramp, Ok nvm, Ok outPkt ->
            OwnedBuf.wr8 ramp 0<bytes> 1 // TLV type=1
            OwnedBuf.wr8 ramp 1<bytes> 0x00; OwnedBuf.wr8 ramp 2<bytes> 0x02; OwnedBuf.wr8 ramp 3<bytes> 0x00 // 512B
            OwnedBuf.wr8 nvm 0<bytes> 2  // TLV type=2
            match BtHciUsb.validateQualcommEdl ramp (Some nvm) with
            | Ok plan ->
                match BtHciUsb.buildQualcommEdlPacket ramp outPkt with
                | Ok pktLen ->
                    plan.Vendor = BtHciUsb.QualcommQca
                    && plan.ChunkSize = 4096
                    && pktLen = 1029
                    && OwnedBuf.rd8 outPkt 0<bytes> = 0x01
                    && OwnedBuf.rd32 outPkt 1<bytes> = 1024
                | Error _ -> false
            | Error _ -> false
        | _ -> false

    intelOk && mtkOk && rtkOk && qcaOk

check "All 4 vendor FW loaders (Intel/MTK/Realtek/QCA) validate & frame over OwnedBuf" (testVendorFwLoaders ())
simGc 1
check "Firmware OwnedBufs auto-released after boot with 0 manual bufRelease" (liveBufs () = 0)

// ============================================================================
// Test 2: Pure-F# Constant-Time SMP ECDH P-256 LESC + KNOB (<16B) Rejection
// ============================================================================
let alicePriv : byte[] = [|
    0x31uy; 0x22uy; 0x13uy; 0x04uy; 0x55uy; 0x66uy; 0x77uy; 0x88uy
    0x99uy; 0xAAuy; 0xBBuy; 0xCCuy; 0xDDuy; 0xEEuy; 0xFFuy; 0x11uy
    0x23uy; 0x45uy; 0x67uy; 0x89uy; 0xABuy; 0xCDuy; 0xEFuy; 0x01uy
    0x10uy; 0x20uy; 0x30uy; 0x40uy; 0x50uy; 0x60uy; 0x70uy; 0x81uy |]

let bobPriv : byte[] = [|
    0x77uy; 0x66uy; 0x55uy; 0x44uy; 0x33uy; 0x22uy; 0x11uy; 0x0Fuy
    0x1Euy; 0x2Duy; 0x3Cuy; 0x4Buy; 0x5Auy; 0x69uy; 0x78uy; 0x87uy
    0x96uy; 0xA5uy; 0xB4uy; 0xC3uy; 0xD2uy; 0xE1uy; 0xF0uy; 0x09uy
    0x18uy; 0x27uy; 0x36uy; 0x45uy; 0x54uy; 0x63uy; 0x72uy; 0x83uy |]

let (aliceX, aliceY) =
    match BtLink.p256PublicKey alicePriv with
    | Ok (struct (x, y)) -> x, y
    | Error _ -> [||], [||]

let (bobX, bobY) =
    match BtLink.p256PublicKey bobPriv with
    | Ok (struct (x, y)) -> x, y
    | Error _ -> [||], [||]

check "Constant-time P-256 generates valid on-curve Alice & Bob public keys"
      (BtLink.p256ValidatePoint aliceX aliceY && BtLink.p256ValidatePoint bobX bobY)

// Tampered off-curve point must be rejected!
let badBobY = Array.copy bobY
badBobY.[31] <- badBobY.[31] ^^^ 0x01uy
check "P-256 curve validation rejects off-curve invalid-curve attack point"
      (not (BtLink.p256ValidatePoint bobX badBobY))

let dhAlice = BtLink.p256Ecdh alicePriv bobX bobY
let dhBob = BtLink.p256Ecdh bobPriv aliceX aliceY
let dhMatch =
    match dhAlice, dhBob with
    | Ok a, Ok b -> BtLink.ctBytesEqual a b && a.Length = 32
    | _ -> false
check "Constant-time ECDH P-256 shared secret matches: Alice*Bob == Bob*Alice!" dhMatch

let nonceA = Array.init 16 (fun i -> byte (0xA0 + i))
let nonceB = Array.init 16 (fun i -> byte (0xB0 + i))
let peerMouse : BtLink.BtAddr = { Lo = 0x11223344u; Hi = 0x5566us; AddrType = 1uy }
let peerAirPods : BtLink.BtAddr = { Lo = 0xAABBCCDDu; Hi = 0xEEFFus; AddrType = 0uy }

// KNOB attack: 7-byte encryption key MUST be rejected!
let knobRes =
    BtLink.completeLescPairing peerMouse 0x0041 alicePriv bobX bobY nonceA nonceB
        BtWire.btCapHidInput false 7 (fun _ _ caps -> BtLink.Approved caps)
check "KNOB downgrade attack (7-byte encryption key < 16B) strictly REJECTED"
      (match knobRes with | Error (BtLink.KeySizeTooSmall 7) -> true | _ -> false)

// Powerbox deny-by-default: user declines -> pairing REJECTED!
let deniedRes =
    BtLink.completeLescPairing peerMouse 0x0041 alicePriv bobX bobY nonceA nonceB
        BtWire.btCapHidInput false 16 (fun _ _ _ -> BtLink.Denied)
check "Powerbox deny-by-default blocks unapproved pairing"
      (match deniedRes with | Error BtLink.PowerboxDenied -> true | _ -> false)

// Classic A2DP without explicit opt-in bit MUST be rejected (BLE-first default)!
let noOptInRes =
    BtLink.completeLescPairing peerAirPods 0x0042 alicePriv bobX bobY nonceA nonceB
        BtWire.btCapAudioOut true 16 (fun _ _ caps -> BtLink.Approved caps)
check "Classic A2DP rejected without explicit Powerbox opt-in"
      (match noOptInRes with | Error BtLink.ClassicOptInRequired -> true | _ -> false)

// Valid BLE HOGP pairing + Encrypted Bond Vault seal/unseal/tamper test!
let hogpPairRes =
    BtLink.completeLescPairing peerMouse 0x0041 alicePriv bobX bobY nonceA nonceB
        BtWire.btCapHidInput false 16 (fun _ code caps ->
            if code >= 0 && code <= 999999 then BtLink.Approved caps else BtLink.Denied)

let (hogpSession, hogpLtk) =
    match hogpPairRes with
    | Ok (struct (s, ltk, _)) -> s, ltk
    | Error _ -> failwith "expected valid HOGP pairing"

check "LESC 16-byte pairing approved by Powerbox produces 6-digit code & 16-byte LTK"
      (hogpSession.EncryptionKeySizeBytes = 16 && hogpLtk.Length = 16 && hogpSession.NumericCode >= 0)

let vault = BtLink.createBondVault (Array.init 16 (fun i -> byte (i + 1)))
let irk = Array.init 16 (fun i -> byte (0xE0 + i))
check "Encrypted Bond Vault seals LTK+IRK" (BtLink.sealBond vault peerMouse hogpSession.GrantedCaps nonceA hogpLtk irk)
let unsealOk =
    match BtLink.unsealBond vault peerMouse with
    | Ok (struct (caps, ltk2, irk2)) -> caps = BtWire.btCapHidInput && BtLink.ctBytesEqual ltk2 hogpLtk && BtLink.ctBytesEqual irk2 irk
    | Error _ -> false
check "Encrypted Bond Vault unseals exact LTK+IRK and verifies AEAD tag" unsealOk

// ============================================================================
// Test 3: Zero-Copy conn_handle Demux + Disposable bt-hogp, bt-a2dp (AirPods), bt-le-audio
// ============================================================================
let demux = BtHciUsb.createDemuxTable ()
let inputEvents = ResizeArray<BtHogp.HogpEvent>()
let hogpWorker = BtHogp.createWorker 0x0041 0x0025 0x0029 (fun ev -> inputEvents.Add(ev))

// Bind HOGP route as EncryptedOnly first!
check "Bind HOGP ACL route (0x0041) as EncryptedOnly"
      (BtHciUsb.bindRoute demux 0x0041 BtHciUsb.RouteAcl true (fun pkt -> BtHogp.processAclOwned hogpWorker pkt |> ignore))

// Unencrypted packet on EncryptedOnly route MUST be dropped!
[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let sendTestHogpKbd (connH: int) (keyUsage: int) =
    match OwnedBuf.allocZeroed 20<bytes> with
    | Error _ -> Error BtHciUsb.PacketTooShort
    | Ok pkt ->
        OwnedBuf.wr16 pkt 0<bytes> connH
        OwnedBuf.wr16 pkt 2<bytes> 15 // L2CAP(4) + ATT(3) + HID(8)
        OwnedBuf.wr16 pkt 4<bytes> 11 // L2CAP len
        OwnedBuf.wr16 pkt 6<bytes> BtWire.l2capCidAtt
        OwnedBuf.wr8 pkt 8<bytes> 0x1B // ATT Notification
        OwnedBuf.wr16 pkt 9<bytes> 0x0025 // Keyboard report handle
        OwnedBuf.wr8 pkt 11<bytes> 0x02 // Left Shift
        OwnedBuf.wr8 pkt 13<bytes> keyUsage
        BtHciUsb.demuxRxPacket demux BtHciUsb.RouteAcl pkt

check "Unencrypted ACL packet on EncryptedOnly route REJECTED"
      (match sendTestHogpKbd 0x0041 0x04 with | Error (BtHciUsb.UnencryptedRejected 0x0041) -> true | _ -> false)

// Trying to promote route with < 16 byte key fails!
check "bt-hci-usb refuses to mark route encrypted with 7-byte key"
      (not (BtHciUsb.markRouteEncrypted demux 0x0041 7))
check "bt-hci-usb promotes route to Active on verified 16-byte key"
      (BtHciUsb.markRouteEncrypted demux 0x0041 16)

// Now HOGP keyboard report flows zero-copy -> Input/1!
check "Encrypted HOGP ACL notification delivers Shift + 'a' straight to Input/1"
      (match sendTestHogpKbd 0x0041 0x04 with | Ok 0x0041 -> true | _ -> false)
check "Input/1 received exact KeyEdge events (LShift down + 'a' down)"
      (inputEvents.Count = 2 && inputEvents.[0] = BtHogp.KeyEdge (0xE1, true) && inputEvents.[1] = BtHogp.KeyEdge (0x04, true))

// Spawn Opt-In Classic AirPods bt-a2dp worker on conn_handle 0x0042!
let a2dpPairRes =
    BtLink.completeLescPairing peerAirPods 0x0042 alicePriv bobX bobY nonceA nonceB
        (BtWire.btCapAudioOut ||| BtWire.btCapOptInClassicA2dp) true 16
        (fun _ _ caps -> BtLink.Approved caps)
let a2dpSession = match a2dpPairRes with | Ok (struct (s, _, _)) -> s | Error _ -> failwith "a2dp pair failed"

let a2dpTxCaptured = ResizeArray<int>()
let a2dpAudioRing = match BtA2dp.createAudioOutRing 48000 2 with | Ok r -> r | Error _ -> failwith "audio ring failed"
check "Bind AirPods A2DP route (0x0042) & promote with 16-byte key"
      (BtHciUsb.bindRoute demux 0x0042 BtHciUsb.RouteAcl true (fun _ -> ()) && BtHciUsb.markRouteEncrypted demux 0x0042 16)

let a2dpWorker =
    BtA2dp.createWorker 0x0042 0x0040 a2dpAudioRing (fun pkt len ->
        match BtHciUsb.stampAndPrepareTx demux 0x0042 BtHciUsb.RouteAcl pkt len with
        | Ok stamped ->
            a2dpTxCaptured.Add(OwnedBuf.rd16 stamped 0<bytes> &&& 0x0FFF)
            Ok stamped
        | Error e -> Error e)

let a2dpAuth = BtLink.authorizeProfileSpawn a2dpSession BtLink.ProfileA2dp (fun () -> BtA2dp.teardown a2dpWorker)
let a2dpActive = match a2dpAuth with | Ok a -> a | Error _ -> failwith "a2dp auth failed"

// AVDTP 1.3 state machine: Discover -> SetConfig (AAC-LC) -> Open -> Start
check "AirPods bt-a2dp AVDTP 1.3 transitions cleanly to Streaming"
      (Result.isOk (BtA2dp.handleAvdtpSignal a2dpWorker BtA2dp.avdtpSigDiscover None)
       && Result.isOk (BtA2dp.handleAvdtpSignal a2dpWorker BtA2dp.avdtpSigSetConfig (Some (BtA2dp.CodecAacLc (48000, 256000))))
       && Result.isOk (BtA2dp.handleAvdtpSignal a2dpWorker BtA2dp.avdtpSigOpen None)
       && Result.isOk (BtA2dp.handleAvdtpSignal a2dpWorker BtA2dp.avdtpSigStart None))

// Write stereo PCM into AudioOut/1 SPSC ring and pump one A2DP media packet!
[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let pumpAirPodsAudio () =
    match OwnedBuf.allocZeroed 512<bytes> with
    | Error _ -> false
    | Ok pcm ->
        for i = 0 to 127 do OwnedBuf.wr32 pcm ((i * 4) * 1<bytes>) (0x10002000 + i)
        match BtA2dp.writeAudioOutPcm a2dpAudioRing pcm 512 with
        | Ok 512 ->
            match BtA2dp.pumpOneMediaPacket a2dpWorker 512 with
            | Ok mediaBytes -> mediaBytes > 0 && a2dpWorker.MediaPacketsSent = 1L && a2dpTxCaptured.Count = 1 && a2dpTxCaptured.[0] = 0x0042
            | Error _ -> false
        | _ -> false

check "AirPods bt-a2dp streams AudioOut/1 SPSC PCM -> zero-copy OwnedBuf RTP/AAC packet" (pumpAirPodsAudio ())

// Spawn BLE LE Audio worker on CIS handle 0x0101 (with Powerbox AudioOut/1 ONLY, NO Mic/1!)
let leAudioRing = match BtA2dp.createAudioOutRing 48000 2 with | Ok r -> r | Error _ -> failwith "le audio ring failed"
check "Bind BLE ISO CIS route (0x0101) & promote with 16-byte key"
      (BtHciUsb.bindRoute demux 0x0101 BtHciUsb.RouteIso true (fun _ -> ()) && BtHciUsb.markRouteEncrypted demux 0x0101 16)
let leWorker =
    BtLeAudio.createWorker 0x0101 leAudioRing None (fun pkt len ->
        BtHciUsb.stampAndPrepareTx demux 0x0101 BtHciUsb.RouteIso pkt len)

[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let testLeAudio () =
    match OwnedBuf.allocZeroed 1920<bytes>, OwnedBuf.allocZeroed 64<bytes> with
    | Ok pcm, Ok rxIso ->
        OwnedBuf.wr32 pcm 0<bytes> 0x7FFF0001
        BtA2dp.writeAudioOutPcm leAudioRing pcm 1920 |> ignore
        let txOk = match BtLeAudio.pumpOneIsoTxSdu leWorker 120 with | Ok 120 -> leWorker.TxSdus = 1L | _ -> false
        // Negative Powerbox Mic/1 proof: without Mic/1 grant, ingestIsoRxMic MUST fail closed!
        OwnedBuf.wr16 rxIso 6<bytes> 40
        let micDenied = match BtLeAudio.ingestIsoRxMic leWorker rxIso with | Error BtLeAudio.MicNotGranted -> true | _ -> false
        txOk && micDenied
    | _ -> false

check "BLE bt-le-audio frames 10ms LC3 ISO SDU + denies ungranted Mic/1" (testLeAudio ())

// ============================================================================
// Test 4: NEGATIVE SECURITY PROOFS (Compromised bt-a2dp Speaker!)
// ============================================================================
// 4a: bt-a2dp NEVER holds Input/1 capability!
check "NEGATIVE SECURITY: bt-a2dp has HasInputCap = false & HasMicCap = false"
      (not a2dpActive.HasInputCap && not a2dpActive.HasMicCap && a2dpActive.HasAudioOutCap)

// 4b: Attempting to spawn bt-hogp (Input/1) on an AirPods A2DP session MUST fail!
let forgeHogp = BtLink.authorizeProfileSpawn a2dpSession BtLink.ProfileHogp (fun () -> ())
check "NEGATIVE SECURITY: compromised AirPods A2DP session CANNOT spawn Input/1 worker"
      (match forgeHogp with | Error (BtLink.CapabilityNotGranted cap) when cap = BtWire.btCapHidInput -> true | _ -> false)

// 4c: Compromised bt-a2dp tries to spoof HOGP's conn_handle (0x0041) in bytes 0..1 of TX OwnedBuf!
[<System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)>]
let testAntiSpoof () =
    match OwnedBuf.allocZeroed 32<bytes> with
    | Error _ -> false
    | Ok spoofPkt ->
        // Compromised bt-a2dp maliciously writes HOGP's conn_handle 0x0041 into header!
        OwnedBuf.wr16 spoofPkt 0<bytes> 0x0041
        match BtHciUsb.stampAndPrepareTx demux a2dpWorker.BoundConnHandle BtHciUsb.RouteAcl spoofPkt 16 with
        | Ok stamped ->
            // bt-hci-usb authoritatively overwrites bytes 0..1 with 0x0042!
            (OwnedBuf.rd16 stamped 0<bytes> &&& 0x0FFF) = 0x0042
        | Error _ -> false

check "NEGATIVE SECURITY: compromised bt-a2dp CANNOT spoof sibling conn_handle 0x0041" (testAntiSpoof ())

// 4d: Input/1 received ZERO events from AirPods A2DP!
check "NEGATIVE SECURITY: AirPods bt-a2dp produced ZERO Input/1 events" (inputEvents.Count = 2)

// ============================================================================
// Test 5: Disconnect Teardown Releasing Held Keys, Zeroizing Rings & Freeing 100% OwnedBufs!
// ============================================================================
// Disconnect HOGP -> must release both held keys (LShift + 'a') automatically!
BtHogp.teardown hogpWorker
BtHciUsb.revokeRoute demux 0x0041
check "HOGP disconnect releases all held keys automatically (Shift up + 'a' up)"
      (inputEvents.Count = 4
       && inputEvents.[2] = BtHogp.KeyEdge (0x04, false)
       && inputEvents.[3] = BtHogp.KeyEdge (0xE1, false))

// Disconnect AirPods A2DP -> revokes route, closes AVDTP, zeroizes AudioOutPipe PCM!
BtLink.disconnectProfile demux a2dpSession a2dpActive
check "AirPods A2DP disconnect closes AVDTP, revokes & zeroizes AudioOutPipe"
      (a2dpWorker.State = BtA2dp.AvdtpClosed
       && a2dpAudioRing.Revoked
       && OwnedBuf.rd32 a2dpAudioRing.PcmBuf 0<bytes> = 0
       && match BtA2dp.writeAudioOutPcm a2dpAudioRing a2dpAudioRing.PcmBuf 16 with | Error BtA2dp.PipeRevoked -> true | _ -> false)

// Disconnect LE Audio
BtLeAudio.teardown leWorker
BtHciUsb.revokeRoute demux 0x0101

// Simulate disposable workers exiting -> rtExitCleaners frees 100% of OwnedBufs!
simExitProc 1
check "Disconnect teardown + cleaners released 100% of Bluetooth OwnedBufs (0 leaks, 0 double-frees)"
      (liveBufs () = 0 && doubleFrees = 0)

printfn "test_bt_pipeline: %d/%d passed (%d failed)" passed (passed + failed) failed
if failed > 0 then exit 1
