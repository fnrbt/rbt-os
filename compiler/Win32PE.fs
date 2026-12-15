/// Win32 PE32 builder — produces a user-mode Windows .exe (x86, 32-bit)
/// from compiled code + string blob. (The bare-metal/UEFI image builder
/// lives in BootImage.fs; this is its user-mode sibling.)
module Fsc.Win32PE

open System
open System.IO
open Fsc.Asm.Encoding
open Fsc.Asm.X64Codec
module Ctx = Fsc.RtContext

// ---- binary writing helpers ----
let private writeU16 (buf: byte[]) (offset: int) (v: uint16) =
    buf.[offset] <- byte (v &&& 0xFFus)
    buf.[offset+1] <- byte (v >>> 8)

let private writeU32 (buf: byte[]) (offset: int) (v: uint32) =
    buf.[offset]   <- byte (v &&& 0xFFu)
    buf.[offset+1] <- byte ((v >>> 8) &&& 0xFFu)
    buf.[offset+2] <- byte ((v >>> 16) &&& 0xFFu)
    buf.[offset+3] <- byte ((v >>> 24) &&& 0xFFu)

let private writeStr (buf: byte[]) (offset: int) (s: string) (maxLen: int) =
    for i in 0 .. min (s.Length - 1) (maxLen - 1) do
        buf.[offset + i] <- byte s.[i]

let imageBase = 0x00400000L
let textRVA = 0x1000

/// Imported functions grouped by DLL. The flat index of a function (its
/// position when all groups are concatenated) is its stable "import id",
/// shared with the userPrelude W32_* constants in Main.fs — keep in sync.
let importGroups = [
    "kernel32.dll", [| "ExitProcess"; "VirtualAlloc"; "GetStdHandle"; "WriteFile"; "Sleep"; "GetModuleHandleA" |]
    "user32.dll",   [| "MessageBoxA"; "RegisterClassA"; "CreateWindowExA"; "DefWindowProcA"; "ShowWindow"; "UpdateWindow"; "GetDC"; "ReleaseDC"; "PeekMessageA"; "TranslateMessage"; "DispatchMessageA"; "FillRect"; "InvalidateRect"; "GetMessageA"; "PostQuitMessage"; "IsWindow"; "LoadCursorA"; "GetAsyncKeyState"; "BeginPaint"; "EndPaint"; "SetTimer"; "KillTimer"; "GetClientRect"; "SetWindowTextA"; "GetWindowTextA"; "SendMessageA"; "EnableWindow"; "MoveWindow" |]
    "gdi32.dll",    [| "CreateSolidBrush"; "Rectangle"; "TextOutA"; "SetTextColor"; "SetBkColor"; "SetBkMode"; "SelectObject"; "DeleteObject"; "GetStockObject"; "CreateCompatibleDC"; "CreateCompatibleBitmap"; "BitBlt"; "DeleteDC" |]
    // comctl32 v5: InitCommonControls registers the classic Win95 control
    // classes (progress bar, trackbar, ...). Appended last so existing
    // flat import ids stay stable.
    "comctl32.dll", [| "InitCommonControls" |]
    // Late additions go in NEW groups at the end (flat ids must not shift).
    // A repeated DLL name is fine: each group gets its own import
    // descriptor with its own ILT/IAT run, which loaders accept.
    "user32.dll",   [| "DestroyWindow"; "GetFocus" |]
    "user32.dll",   [| "CreateMenu"; "CreatePopupMenu"; "AppendMenuA"; "SetMenu"; "GetWindowRect" |]
    "user32.dll",   [| "IsDialogMessageA"; "CreateAcceleratorTableA"; "TranslateAcceleratorA" |]
    "comdlg32.dll", [| "GetOpenFileNameA"; "GetSaveFileNameA" |]
    "kernel32.dll", [| "CreateFileA"; "ReadFile"; "CloseHandle"; "GetPrivateProfileStringA"; "WritePrivateProfileStringA" |]
    "gdi32.dll",    [| "CreateFontA"; "GetTextExtentPoint32A" |]
    "kernel32.dll", [| "CreateThread" |]
    "user32.dll",   [| "PostMessageA" |]
]
let imports = importGroups |> List.collect (fun (_, fns) -> List.ofArray fns) |> List.toArray
let numImports = imports.Length
let numDlls = importGroups.Length

let idxExitProcess = 0
let idxVirtualAlloc = 1
let idxGetStdHandle = 2
let idxWriteFile = 3

/// Thunk index of each flat import, accounting for the null terminator that
/// ends each DLL's ILT/IAT run, plus the total thunk-slot count.
let thunkIndex, totalThunks =
    let arr = Array.zeroCreate numImports
    let mutable g = 0
    let mutable t = 0
    for (_, fns) in importGroups do
        for _ in fns do arr.[g] <- t; g <- g + 1; t <- t + 1
        t <- t + 1   // null terminator after this DLL
    arr, t

let heapSize = 0x00400000L   // 4 MB per semispace
/// Builtin-table index that holds the rt_putc helper (matches Compiler.fs).
let putcBuiltinId = 12
/// Static scratch region (bytes) for building Win32 structs (WNDCLASS, MSG, RECT).
let scratchSize = 1024

let private align n v = ((v + n - 1) / n) * n

// --- small x86 instruction helpers (arch64 must be false) ---
let private pushImm32 (v: int64) = Array.append [| 0x68uy |] (BitConverter.GetBytes(int32 v))
let private pushImm8 (v: int) = [| 0x6Auy; byte v |]
let private callAbs (slotVA: int64) =       // call dword [slotVA]
    Array.append [| 0xFFuy; 0x15uy |] (BitConverter.GetBytes(int32 slotVA))
let private storeAbsReg (reg: Reg) (va: int64) =   // mov [va], reg
    Array.append [| 0x89uy; modrm 0b00 (Reg.low3 reg) 0b101 |] (BitConverter.GetBytes(int32 va))

/// rt_putc(charCode): WriteFile(hStdOut, &charByte, 1, &written, NULL)
let genPutc (hStdOutVA: int64) (writeFileSlotVA: int64) : byte[] =
    use ms = new MemoryStream()
    let w (b: byte[]) = ms.Write(b, 0, b.Length)
    w (X64.push Reg.RBP)
    w (X64.movRegReg Reg.RBP Reg.RSP)
    w (X64.subImm32 Reg.RSP 4)
    w (pushImm8 0)                              // lpOverlapped
    w (leaRegMemDisp8 Reg.RAX Reg.RBP -4y)      // &written
    w (X64.push Reg.RAX)
    w (pushImm8 1)                              // nNumberOfBytesToWrite
    w (leaRegMemDisp8 Reg.RAX Reg.RBP 8y)       // &char (low byte of pushed arg)
    w (X64.push Reg.RAX)
    w (movabsLoadRax hStdOutVA)                 // EAX = hStdOut
    w (X64.push Reg.RAX)
    w (callAbs writeFileSlotVA)
    w (X64.xorRegReg Reg.RAX Reg.RAX)           // return unit (0)
    w (X64.movRegReg Reg.RSP Reg.RBP)
    w (X64.pop Reg.RBP)
    w (X64.ret ())
    ms.ToArray()

/// rt_gc_abort: ExitProcess(0xFFFFFFFF) — heap exhausted, no GC on x86
let genGcAbort (exitProcessSlotVA: int64) : byte[] =
    Array.concat [ pushImm8 0xFF; callAbs exitProcessSlotVA; [| 0xC3uy |] ]

/// Scratch offset holding the WndProc closure pointer (set by the program
/// before CreateWindowExA).
let wndProcSlot = 296

/// WndProc bridge. Windows calls this stdcall:
///   LRESULT WndProc(HWND, UINT msg, WPARAM, LPARAM)   (callee cleans, ret 16)
/// It loads a *closure* pointer from a fixed scratch slot and invokes it in
/// our closure ABI: (env, hwnd, msg, wparam, lparam) with env first. A
/// closure is used (not a top-level function) because closures have a stable
/// env-first parameter shape, whereas a top-level function's hidden captured
/// params are unpredictable. ESI=context; EBX/ESI/EDI/EBP are preserved for
/// the Windows caller.
let genWndProcThunk (ctxVA: int64) (wndProcSlotVA: int64) : byte[] =
    use ms = new MemoryStream()
    let w (b: byte[]) = ms.Write(b, 0, b.Length)
    let pushMem (disp: byte) = w [| 0xFFuy; 0x75uy; disp |]   // push dword [ebp+disp]
    w (X64.push Reg.RBP)
    w (X64.movRegReg Reg.RBP Reg.RSP)
    w (X64.push Reg.RBX)
    w (X64.push Reg.RSI)
    w (X64.push Reg.RDI)
    w (X64.movImm64 Reg.RSI (uint64 (uint32 ctxVA)))   // mov esi, ctxVA
    w (movabsLoadRax wndProcSlotVA)                    // mov eax, [slot] = closure
    // push closure-call args: lparam, wparam, msg, hwnd, env(closure)
    pushMem 0x14uy   // lparam
    pushMem 0x10uy   // wparam
    pushMem 0x0Cuy   // msg
    pushMem 0x08uy   // hwnd
    w (X64.push Reg.RAX)                               // env (closure) — first param
    w (movRegMemDisp32 Reg.RAX Reg.RAX 8)              // EAX = funcPtr (= [closure+8])
    w (callReg Reg.RAX)
    w (X64.addImm32 Reg.RSP 20)
    w (X64.pop Reg.RDI)
    w (X64.pop Reg.RSI)
    w (X64.pop Reg.RBX)
    w (X64.pop Reg.RBP)
    w [| 0xC2uy; 0x10uy; 0x00uy |]   // ret 16
    ms.ToArray()

/// Thread-entry bridge. CreateThread calls this stdcall:
///   DWORD WINAPI ThreadProc(LPVOID param)   (callee cleans, ret 4)
/// param is a *closure* pointer. A new thread starts with undefined ESI/EDI,
/// so the thunk re-establishes ESI=context (and EDI=alloc pointer from the
/// context) before invoking the worker closure env-first with no args. The
/// worker must NOT allocate (the bump pointer is shared and unsynchronised);
/// it marshals results to the UI thread via PostMessage.
let genThreadThunk (ctxVA: int64) : byte[] =
    use ms = new MemoryStream()
    let w (b: byte[]) = ms.Write(b, 0, b.Length)
    w (X64.push Reg.RBP)
    w (X64.movRegReg Reg.RBP Reg.RSP)
    w (X64.push Reg.RBX)
    w (X64.push Reg.RSI)
    w (X64.push Reg.RDI)
    w (X64.movImm64 Reg.RSI (uint64 (uint32 ctxVA)))   // mov esi, ctxVA
    w (movRegMemDisp32 Reg.RDI Reg.RSI Ctx.CtxOff.AllocPtr)   // edi = [ctx+AllocPtr]
    w [| 0x8Buy; 0x45uy; 0x08uy |]                     // mov eax, [ebp+8] = param (closure)
    w (X64.push Reg.RAX)                               // env (closure) — first param
    w (movRegMemDisp32 Reg.RAX Reg.RAX 8)              // eax = funcPtr = [closure+8]
    w (callReg Reg.RAX)
    w (X64.addImm32 Reg.RSP 4)
    w (X64.movImm64 Reg.RAX 0UL)                       // return 0
    w (X64.pop Reg.RDI)
    w (X64.pop Reg.RSI)
    w (X64.pop Reg.RBX)
    w (X64.pop Reg.RBP)
    w [| 0xC2uy; 0x04uy; 0x00uy |]   // ret 4
    ms.ToArray()

/// Entry stub: allocate heap, init context heap fields, get stdout handle,
/// call main(ctxVA), ExitProcess(result).
let genStub (mainVA: int64) (ctxVA: int64) (hStdOutVA: int64)
            (slot: int -> int64) (stubStartVA: int64) : byte[] =
    use ms = new MemoryStream()
    let w (b: byte[]) = ms.Write(b, 0, b.Length)
    // VirtualAlloc(NULL, 2*heapSize, MEM_COMMIT|MEM_RESERVE, PAGE_READWRITE)
    w (pushImm8 4)                              // PAGE_READWRITE
    w (pushImm32 0x3000L)                       // MEM_COMMIT|MEM_RESERVE
    w (pushImm32 (heapSize * 2L))
    w (pushImm8 0)                              // lpAddress = NULL
    w (callAbs (slot idxVirtualAlloc))          // EAX = heap base
    w (storeAbsReg Reg.RAX (ctxVA + int64 Ctx.CtxOff.AllocPtr))
    w (storeAbsReg Reg.RAX (ctxVA + int64 Ctx.CtxOff.YoungFromBase))
    w (X64.movRegReg Reg.RCX Reg.RAX)
    w (X64.addImm32 Reg.RCX (int32 heapSize))
    w (storeAbsReg Reg.RCX (ctxVA + int64 Ctx.CtxOff.AllocEnd))
    w (storeAbsReg Reg.RCX (ctxVA + int64 Ctx.CtxOff.YoungToBase))
    // GetStdHandle(STD_OUTPUT_HANDLE = -11)
    w (pushImm8 0xF5)                           // -11 sign-extended
    w (callAbs (slot idxGetStdHandle))
    w (storeAbsReg Reg.RAX hStdOutVA)
    // call main(ctxVA)
    w (pushImm32 ctxVA)
    let callPos = int ms.Position
    w (X64.callRel32 0)                         // patched below
    w (X64.addImm32 Reg.RSP 4)
    // ExitProcess(eax)
    w (X64.push Reg.RAX)
    w (callAbs (slot idxExitProcess))
    w (X64.ret ())
    let bytes = ms.ToArray()
    // Patch call main rel32: target = mainVA, from (stubStartVA + callPos + 5)
    let rel = mainVA - (stubStartVA + int64 callPos + 5L)
    let rb = BitConverter.GetBytes(int32 rel)
    Array.blit rb 0 bytes (callPos + 1) 4
    bytes

// Sizes are constant regardless of the (4-byte) addresses baked in, so we
// can compute them up front with placeholder VAs.
let stubSize = (genStub 0L 0L 0L (fun _ -> 0L) 0L).Length
let putcSize = (genPutc 0L 0L).Length
let gcAbortSize = (genGcAbort 0L).Length
let thunkSize = (genWndProcThunk 0L 0L).Length
let threadThunkSize = (genThreadThunk 0L).Length
let helpersSize = putcSize + gcAbortSize + thunkSize + threadThunkSize

/// Resolved byte offsets (within .text) and derived VAs for one program.
type Layout = {
    StubOff: int; PutcOff: int; GcAbortOff: int; ThunkOff: int; ThreadThunkOff: int; CodeOff: int
    StrBlobOff: int; FuncTableOff: int; BuiltinTableOff: int
    CtxOff: int; HStdOutOff: int; ScratchOff: int; IatPtrTableOff: int
    ImportDirOff: int; IltOff: int; IatOff: int
    NameOffsets: int[]; DllNameOffsets: int[]; TextSize: int
}

let private nameEntrySize (s: string) = align 2 (2 + s.Length + 1)

/// Compute the full section layout. Depends only on sizes the compiler knows
/// after a first pass, so Main and buildWin32PE derive identical layouts.
let computeLayout (codeLen: int) (blobLen: int) (numFuncs: int) (numBuiltins: int) : Layout =
    let stubOff = 0
    let putcOff = stubOff + stubSize
    let gcAbortOff = putcOff + putcSize
    let thunkOff = gcAbortOff + gcAbortSize
    let threadThunkOff = thunkOff + thunkSize
    let codeOff = threadThunkOff + threadThunkSize
    let strBlobOff = align 8 (codeOff + codeLen)
    let funcTableOff = align 8 (strBlobOff + blobLen)
    let builtinTableOff = funcTableOff + numFuncs * 8
    let ctxOff = align 8 (builtinTableOff + numBuiltins * 8)
    let hStdOutOff = ctxOff + Ctx.CtxOff.ContextSize
    let scratchOff = align 16 (hStdOutOff + 8)
    // contiguous id -> IAT-slot-VA table, so win32_call works with a runtime id
    let iatPtrTableOff = scratchOff + scratchSize
    let importDirOff = align 4 (iatPtrTableOff + numImports * 4)
    let iltOff = importDirOff + 20 * (numDlls + 1)
    let iatOff = iltOff + totalThunks * 4
    let namesOff = iatOff + totalThunks * 4
    let nameOffsets =
        let mutable o = namesOff
        imports |> Array.map (fun s -> let r = o in o <- o + nameEntrySize s; r)
    let dllNamesStart = namesOff + (imports |> Array.sumBy nameEntrySize)
    let dllNameOffsets =
        let mutable o = dllNamesStart
        importGroups |> List.map (fun (dll, _) -> let r = o in o <- o + dll.Length + 1; r)
        |> List.toArray
    let textSize = dllNamesStart + (importGroups |> List.sumBy (fun (dll, _) -> dll.Length + 1))
    { StubOff = stubOff; PutcOff = putcOff; GcAbortOff = gcAbortOff; ThunkOff = thunkOff; ThreadThunkOff = threadThunkOff; CodeOff = codeOff
      StrBlobOff = strBlobOff; FuncTableOff = funcTableOff; BuiltinTableOff = builtinTableOff
      CtxOff = ctxOff; HStdOutOff = hStdOutOff; ScratchOff = scratchOff; IatPtrTableOff = iatPtrTableOff
      ImportDirOff = importDirOff; IltOff = iltOff; IatOff = iatOff
      NameOffsets = nameOffsets; DllNameOffsets = dllNameOffsets; TextSize = textSize }

let vaOfOff (off: int) = imageBase + int64 textRVA + int64 off
/// Absolute VA of import g's IAT slot (where the loader writes its address).
let iatSlotVA (lay: Layout) (g: int) = vaOfOff (lay.IatOff + thunkIndex.[g] * 4)
let scratchVA (lay: Layout) = vaOfOff lay.ScratchOff
let wndProcThunkVA (lay: Layout) = vaOfOff lay.ThunkOff
let threadThunkVA (lay: Layout) = vaOfOff lay.ThreadThunkOff
/// VA of the contiguous table mapping import id -> its IAT slot VA.
let iatPtrTableVA (lay: Layout) = vaOfOff lay.IatPtrTableOff

/// VA of the string blob given the compiled code length (8-aligned).
let strBlobVA (codeLen: int) : int64 =
    imageBase + int64 textRVA + int64 (align 8 (stubSize + helpersSize + codeLen))

/// The application manifest: requests comctl32 v6, so the loader maps the
/// themed (visual-styles) common controls instead of the Win95 classic ones,
/// and declares the app DPI-aware.
let private manifestXml =
    "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>\r\n" +
    "<assembly xmlns=\"urn:schemas-microsoft-com:asm.v1\" manifestVersion=\"1.0\">\r\n" +
    "  <dependency><dependentAssembly><assemblyIdentity type=\"win32\" " +
    "name=\"Microsoft.Windows.Common-Controls\" version=\"6.0.0.0\" " +
    "processorArchitecture=\"*\" publicKeyToken=\"6595b64144ccf1df\" language=\"*\"/>" +
    "</dependentAssembly></dependency>\r\n" +
    "</assembly>\r\n"

/// Build a .rsrc section blob holding a single RT_MANIFEST resource. The
/// resource directory's subdirectory pointers are offsets from the blob start
/// (high bit set); the leaf data entry's OffsetToData is an absolute RVA, so
/// the blob's load RVA must be passed in.
let private buildRsrc (rsrcRVA: int) : byte[] =
    let man = System.Text.Encoding.UTF8.GetBytes(manifestXml)
    let dataAt = 0x58                       // manifest bytes start here in the blob
    let total = ((dataAt + man.Length + 3) / 4) * 4
    let b = Array.zeroCreate<byte> total
    let dir (off: int) (nId: int) =         // IMAGE_RESOURCE_DIRECTORY, nId id-entries
        writeU16 b (off + 14) (uint16 nId)
    let entId (off: int) (id: int) (child: int) =   // _DIRECTORY_ENTRY
        writeU32 b off (uint32 id)
        writeU32 b (off + 4) (uint32 child)
    dir 0x00 1                              // root: 1 id entry
    entId 0x10 24 (0x80000000 ||| 0x18)     // type RT_MANIFEST -> subdir @0x18
    dir 0x18 1                              // type dir
    entId 0x28 1 (0x80000000 ||| 0x30)      // resource id 1 -> subdir @0x30
    dir 0x30 1                              // name dir
    entId 0x40 1033 0x48                    // lang 1033 -> data entry @0x48 (leaf)
    writeU32 b 0x48 (uint32 (rsrcRVA + dataAt))   // OffsetToData = absolute RVA
    writeU32 b (0x48 + 4) (uint32 man.Length)     // Size
    Array.blit man 0 b dataAt man.Length
    b

/// GC tables baked into the image so the collector can run. Bytes are the
/// flat 8-byte-int format the JIT path uses (see Runner.fs). CheneyOffset is
/// the code offset of $rt_cheneyCollect, or -1 to keep aborting on heap-full.
type GcImage = {
    TypeDescBytes: byte[]
    StackMapBytes: byte[]
    StackMapCount: int
    FuncGcInfoBytes: byte[]
    FuncGcInfoCount: int
    CheneyOffset: int
}
let noGc = { TypeDescBytes = [||]; StackMapBytes = [||]; StackMapCount = 0
             FuncGcInfoBytes = [||]; FuncGcInfoCount = 0; CheneyOffset = -1 }

/// Build an x86 Win32 PE32 executable.
///   code:        compiled x86 machine code (main first), strings already
///                addressed at (strBlobVA code.Length).
///   stringBlob:  the string objects concatenated in VA order.
///   funcTable:   (name, offset-in-code) pairs.
///   numBuiltins: size of the builtin table (slot 0 = rt_putc).
let buildWin32PE (code: byte[]) (stringBlob: byte[]) (funcTable: (string * int) list) (numBuiltins: int) (gc: GcImage) : byte[] =
    let align n v = ((v + n - 1) / n) * n
    let ib = imageBase
    let textRVA = textRVA
    let lay = computeLayout code.Length stringBlob.Length funcTable.Length numBuiltins
    // GC tables live at the end of .text (after the import layout). Their
    // positions don't affect any other offset, so they're placed here rather
    // than threaded through computeLayout.
    let typeDescOff = align 8 lay.TextSize
    let stackMapOff = align 8 (typeDescOff + gc.TypeDescBytes.Length)
    let funcGcInfoOff = align 8 (stackMapOff + gc.StackMapBytes.Length)
    let textSize = funcGcInfoOff + gc.FuncGcInfoBytes.Length

    let rvaOf off = textRVA + off
    let vaOf off = ib + int64 (textRVA + off)

    // --- Resolve VAs used by stub/helpers ---
    let ctxVA = vaOf lay.CtxOff
    let hStdOutVA = vaOf lay.HStdOutOff
    let mainVA = vaOf lay.CodeOff
    let iatSlotVA i = iatSlotVA lay i
    let stubStartVA = vaOf lay.StubOff

    // --- Build the section image ---
    let text = Array.zeroCreate<byte> textSize
    let put (off: int) (bytes: byte[]) = Array.blit bytes 0 text off bytes.Length

    put lay.StubOff (genStub mainVA ctxVA hStdOutVA iatSlotVA stubStartVA)
    put lay.PutcOff (genPutc hStdOutVA (iatSlotVA idxWriteFile))
    put lay.GcAbortOff (genGcAbort (iatSlotVA idxExitProcess))
    // WndProc bridge → calls the closure whose pointer the program stores in
    // the fixed scratch slot before creating its window.
    let wndProcSlotVA = vaOf (lay.ScratchOff + wndProcSlot)
    put lay.ThunkOff (genWndProcThunk ctxVA wndProcSlotVA)
    put lay.ThreadThunkOff (genThreadThunk ctxVA)
    put lay.CodeOff code
    put lay.StrBlobOff stringBlob

    // Func table: each slot = VA of (codeVA + offset). 8-byte slots, low dword used.
    funcTable |> List.iteri (fun i (_, offset) ->
        writeU32 text (lay.FuncTableOff + i * 8) (uint32 (vaOf (lay.CodeOff + offset))))
    // Builtin table: rt_putc at the win32_putc slot
    if numBuiltins > putcBuiltinId then
        writeU32 text (lay.BuiltinTableOff + putcBuiltinId * 8) (uint32 (vaOf lay.PutcOff))

    // Context static fields (heap fields filled at runtime by the stub).
    writeU32 text (lay.CtxOff + Ctx.CtxOff.GcTrampoline) (uint32 (vaOf lay.GcAbortOff))
    writeU32 text (lay.CtxOff + Ctx.CtxOff.FuncTableBase) (uint32 (vaOf lay.FuncTableOff))
    writeU32 text (lay.CtxOff + Ctx.CtxOff.FuncTableCount) (uint32 funcTable.Length)
    writeU32 text (lay.CtxOff + Ctx.CtxOff.BuiltinTableBase) (uint32 (vaOf lay.BuiltinTableOff))
    writeU32 text (lay.CtxOff + Ctx.CtxOff.BuiltinTableCount) (uint32 numBuiltins)
    writeU32 text (lay.CtxOff + Ctx.CtxOff.CodeBaseAddr) (uint32 mainVA)

    // GC tables + context wiring (only when a collector was compiled in).
    if gc.CheneyOffset >= 0 then
        Array.blit gc.TypeDescBytes 0 text typeDescOff gc.TypeDescBytes.Length
        Array.blit gc.StackMapBytes 0 text stackMapOff gc.StackMapBytes.Length
        Array.blit gc.FuncGcInfoBytes 0 text funcGcInfoOff gc.FuncGcInfoBytes.Length
        if gc.TypeDescBytes.Length > 0 then
            writeU32 text (lay.CtxOff + Ctx.CtxOff.TypeDescTable) (uint32 (vaOf typeDescOff))
        writeU32 text (lay.CtxOff + Ctx.CtxOff.StackMapTable) (uint32 (vaOf stackMapOff))
        writeU32 text (lay.CtxOff + Ctx.CtxOff.StackMapCount) (uint32 gc.StackMapCount)
        writeU32 text (lay.CtxOff + Ctx.CtxOff.FuncGcInfoBase) (uint32 (vaOf funcGcInfoOff))
        writeU32 text (lay.CtxOff + Ctx.CtxOff.FuncGcInfoCount) (uint32 gc.FuncGcInfoCount)
        writeU32 text (lay.CtxOff + Ctx.CtxOff.YoungSize) (uint32 (int heapSize))
        // override the abort trampoline with the real collector
        writeU32 text (lay.CtxOff + Ctx.CtxOff.GcTrampoline) (uint32 (vaOf (lay.CodeOff + gc.CheneyOffset)))

    // Import descriptors — one per DLL, plus a null terminator descriptor.
    importGroups |> List.iteri (fun d (_, fns) ->
        // global index of this DLL's first function = thunk run start
        let firstG = imports |> Array.findIndex ((=) fns.[0])
        let runStart = thunkIndex.[firstG]
        let descOff = lay.ImportDirOff + d * 20
        writeU32 text descOff (uint32 (rvaOf (lay.IltOff + runStart * 4)))        // OriginalFirstThunk
        writeU32 text (descOff + 12) (uint32 (rvaOf lay.DllNameOffsets.[d]))      // Name
        writeU32 text (descOff + 16) (uint32 (rvaOf (lay.IatOff + runStart * 4))) // FirstThunk
        writeStr text lay.DllNameOffsets.[d] (fst importGroups.[d]) (fst importGroups.[d]).Length)
    // ILT + IAT thunks (per-import hint/name RVA); null terminators stay zero.
    imports |> Array.iteri (fun g _ ->
        let t = thunkIndex.[g]
        writeU32 text (lay.IltOff + t * 4) (uint32 (rvaOf lay.NameOffsets.[g]))
        writeU32 text (lay.IatOff + t * 4) (uint32 (rvaOf lay.NameOffsets.[g])))
    // Hint/name entries
    imports |> Array.iteri (fun g s ->
        writeStr text (lay.NameOffsets.[g] + 2) s s.Length)

    // Contiguous id -> IAT-slot-VA table (lets win32_call dispatch with a runtime id)
    imports |> Array.iteri (fun g _ ->
        writeU32 text (lay.IatPtrTableOff + g * 4) (uint32 (iatSlotVA g)))

    // --- PE headers ---
    let fileAlignment = 0x200
    let sectionAlignment = 0x1000
    let dosHeaderSize = 64
    let dosStubSize = 64
    let peSignatureSize = 4
    let coffHeaderSize = 20
    let optHeaderStdSize = 28          // PE32 standard fields (includes BaseOfData)
    let optHeaderWinSize = 68          // PE32 windows-specific (32-bit fields)
    let dataDirSize = 8 * 16
    let sectionHeaderSize = 40
    let optionalHeaderSize = optHeaderStdSize + optHeaderWinSize + dataDirSize  // 224
    let totalHeaderSize = dosHeaderSize + dosStubSize + peSignatureSize + coffHeaderSize + optionalHeaderSize + 2 * sectionHeaderSize
    let alignedHeaderSize = align fileAlignment totalHeaderSize
    let textRawSize = align fileAlignment textSize
    let textVirtualSize = align sectionAlignment textSize
    // .rsrc holds the application manifest (themed common controls).
    let rsrcRVA = textRVA + textVirtualSize
    let rsrc = buildRsrc rsrcRVA
    let rsrcRawSize = align fileAlignment rsrc.Length
    let rsrcVirtualSize = align sectionAlignment rsrc.Length
    let rsrcFileOff = alignedHeaderSize + textRawSize
    let imageSize = align sectionAlignment (alignedHeaderSize + textVirtualSize + rsrcVirtualSize)

    let pe = Array.zeroCreate (alignedHeaderSize + textRawSize + rsrcRawSize)
    let mutable p = 0
    let peOffset = dosHeaderSize + dosStubSize
    writeU16 pe 0 0x5A4Dus
    writeU32 pe 60 (uint32 peOffset)
    p <- peOffset
    pe.[p] <- 0x50uy; pe.[p+1] <- 0x45uy; p <- p + 4   // "PE\0\0"

    // COFF header
    writeU16 pe p 0x014Cus                              // Machine: i386
    writeU16 pe (p+2) 2us                               // NumberOfSections (.text, .rsrc)
    writeU16 pe (p+16) (uint16 optionalHeaderSize)
    writeU16 pe (p+18) 0x0102us                         // EXECUTABLE_IMAGE | 32BIT_MACHINE
    p <- p + coffHeaderSize

    // Optional header — standard (PE32)
    writeU16 pe p 0x010Bus                              // Magic: PE32
    pe.[p+2] <- 14uy
    writeU32 pe (p+4) (uint32 textSize)                 // SizeOfCode
    writeU32 pe (p+16) (uint32 (rvaOf lay.StubOff))     // AddressOfEntryPoint = stub
    writeU32 pe (p+20) (uint32 textRVA)                 // BaseOfCode
    writeU32 pe (p+24) (uint32 textRVA)                 // BaseOfData
    p <- p + optHeaderStdSize

    // Optional header — windows-specific (PE32, 32-bit fields)
    writeU32 pe p (uint32 ib)                           // +0  ImageBase
    writeU32 pe (p+4) (uint32 sectionAlignment)         // +4  SectionAlignment
    writeU32 pe (p+8) (uint32 fileAlignment)            // +8  FileAlignment
    writeU16 pe (p+12) 4us                              // +12 MajorOSVersion
    writeU16 pe (p+20) 4us                              // +20 MajorSubsystemVersion
    writeU32 pe (p+28) (uint32 imageSize)               // +28 SizeOfImage
    writeU32 pe (p+32) (uint32 alignedHeaderSize)       // +32 SizeOfHeaders
    writeU16 pe (p+40) 3us                              // +40 Subsystem: WINDOWS_CUI
    writeU32 pe (p+44) 0x100000u                        // +44 SizeOfStackReserve
    writeU32 pe (p+48) 0x1000u                          // +48 SizeOfStackCommit
    writeU32 pe (p+52) 0x100000u                        // +52 SizeOfHeapReserve
    writeU32 pe (p+56) 0x1000u                          // +56 SizeOfHeapCommit
    writeU32 pe (p+64) 16u                              // +64 NumberOfRvaAndSizes
    p <- p + optHeaderWinSize

    // Data directories: [1] Import, [2] Resource, [12] IAT
    let dd = p
    writeU32 pe (dd + 1*8) (uint32 (rvaOf lay.ImportDirOff))
    writeU32 pe (dd + 1*8 + 4) (uint32 ((numDlls + 1) * 20))
    writeU32 pe (dd + 2*8) (uint32 rsrcRVA)
    writeU32 pe (dd + 2*8 + 4) (uint32 rsrc.Length)
    writeU32 pe (dd + 12*8) (uint32 (rvaOf lay.IatOff))
    writeU32 pe (dd + 12*8 + 4) (uint32 (totalThunks * 4))
    p <- p + dataDirSize

    // Section header: .text (RWX so the runtime can fill tables/context/heap ptrs)
    writeStr pe p ".text" 8
    writeU32 pe (p+8) (uint32 textVirtualSize)
    writeU32 pe (p+12) (uint32 textRVA)
    writeU32 pe (p+16) (uint32 textRawSize)
    writeU32 pe (p+20) (uint32 alignedHeaderSize)
    writeU32 pe (p+36) 0xE0000020u                      // CODE|EXECUTE|READ|WRITE
    p <- p + sectionHeaderSize

    // Section header: .rsrc (initialized data, read-only)
    writeStr pe p ".rsrc" 8
    writeU32 pe (p+8) (uint32 rsrcVirtualSize)
    writeU32 pe (p+12) (uint32 rsrcRVA)
    writeU32 pe (p+16) (uint32 rsrcRawSize)
    writeU32 pe (p+20) (uint32 rsrcFileOff)
    writeU32 pe (p+36) 0x40000040u                      // INITIALIZED_DATA|READ

    Array.blit text 0 pe alignedHeaderSize text.Length
    Array.blit rsrc 0 pe rsrcFileOff rsrc.Length
    pe

