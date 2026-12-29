module EnvMemoryProbe

// Environment memory (syscall 0x63) driven by real ring-3 code. The guests are
// position-independent, use no stack, and keep every ID they are given in a
// callee-saved register. A failed guest check exits with its check number.

type private Code = ResizeArray<byte>
type private Arg =
    | Imm of int
    | Reg of int

// x86-64 register numbers.
let private rax = 0
let private rcx = 1
let private rdx = 2
let private rbx = 3
let private rbp = 5
let private rsi = 6
let private rdi = 7
let private r8 = 8
let private r10 = 10
let private r12 = 12
let private r13 = 13
let private r14 = 14
let private r15 = 15

// Short jump opcodes.
let private je = 0x74
let private jge = 0x7D
let private jg = 0x7F

let private windowVa = UserProcess.userWindowBase + 0x08000000L
let private tooManyPages = 0x100000
let private pattern = 0x5A17C0DE

// ---- emitter ----------------------------------------------------------------

let private emit (code: Code) (bytes: int[]) : unit =
    for value in bytes do code.Add (byte value)

let private emit32 (code: Code) (value: int) : unit =
    for i = 0 to 3 do code.Add (byte ((value >>> (8 * i)) &&& 0xFF))

let private emit64 (code: Code) (value: int64) : unit =
    for i = 0 to 7 do code.Add (byte ((value >>> (8 * i)) &&& 0xFFL))

// mov target, source. Immediates are sign-extended.
let private move (code: Code) (target: int) (source: Arg) : unit =
    match source with
    | Imm value ->
        emit code [| 0x48 ||| (target >>> 3); 0xC7; 0xC0 ||| (target &&& 7) |]
        emit32 code value
    | Reg from ->
        emit code [| 0x48 ||| ((from >>> 3) <<< 2) ||| (target >>> 3); 0x89
                     0xC0 ||| ((from &&& 7) <<< 3) ||| (target &&& 7) |]

let private exitWith (code: Code) (status: int) : unit =
    emit code [| 0xBF |] // mov edi, status
    emit32 code status
    emit code [| 0xB8 |] // mov eax, 0x62
    emit32 code 0x62
    emit code [| 0x0F; 0x05; 0x0F; 0x0B |] // syscall; ud2

// Continue if the condition holds, otherwise exit with the check number.
let private check (code: Code) (condition: int) (number: int) : unit =
    emit code [| condition; 14 |] // the size of exitWith
    exitWith code number

let private compareImm (code: Code) (value: int) : unit =
    emit code [| 0x48; 0x3D |] // cmp rax, imm32
    emit32 code value

// The result stays in rax. Only rcx and r11 may be lost besides.
let private call (code: Code) (op: int) (arg: Arg) (arg2: Arg) (arg3: Arg) (arg4: Arg) : unit =
    move code rdi (Imm op)
    move code rsi arg
    move code rdx arg2
    move code r10 arg3
    move code r8 arg4
    move code rax (Imm 0x63)
    emit code [| 0x0F; 0x05 |]

let private expect (code: Code) (number: int) (value: int) : unit =
    compareImm code value
    check code je number

let private call1 (code: Code) op arg : unit = call code op arg (Imm 0) (Imm 0) (Imm 0)
let private call2 (code: Code) op arg arg2 : unit = call code op arg arg2 (Imm 0) (Imm 0)

// The remaining pages of a scope.
let private expectFree (code: Code) (number: int) (scope: Arg) (pages: int) : unit =
    call1 code 0 scope
    expect code number pages

// The root scope has `used` pages fewer than the baseline in r15.
let private expectRootUsed (code: Code) (number: int) (used: int) : unit =
    call1 code 0 (Imm 0)
    compareImm code 0
    check code jge number
    emit code [| 0x48; 0x05 |] // add rax, used
    emit32 code used
    emit code [| 0x4C; 0x39; 0xF8 |] // cmp rax, r15
    check code je number

// Store a fresh ID, which must be positive.
let private keepId (code: Code) (number: int) (target: int) : unit =
    compareImm code 0
    check code jg number
    move code target (Reg rax)

let private childScope code number parent pages target : unit =
    call2 code 1 parent (Imm pages)
    keepId code number target

let private allocate code number scope pages target : unit =
    call2 code 2 scope (Imm pages)
    keepId code number target

let private mapFails code number grant index offset count : unit =
    call code 3 grant (Imm index) (Imm offset) (Imm count)
    expect code number -1

// Map, check the returned address and keep it.
let private map code number grant index offset count target : unit =
    call code 3 grant (Imm index) (Imm offset) (Imm count)
    emit code [| 0x48; 0xB9 |] // movabs rcx, expected
    emit64 code (windowVa + int64 index * 4096L)
    emit code [| 0x48; 0x39; 0xC8 |] // cmp rax, rcx
    check code je number
    move code target (Reg rax)

let private succeed (code: Code) (number: int) (op: int) (arg: Arg) : unit =
    call1 code op arg
    expect code number 0

let private expectZero (code: Code) (number: int) (address: int) (pages: int) : unit =
    move code rdi (Reg address)
    move code rcx (Imm (pages * 512))
    emit code [| 0x31; 0xC0; 0xFC; 0xF3; 0x48; 0xAF |] // xor eax, eax; cld; repe scasq
    check code je number

// Memory operands: the address register must be r13 or r14, which need no SIB byte.
let private store (code: Code) (address: int) (offset: int) (value: int) : unit =
    move code rax (Imm value)
    emit code [| 0x49; 0x89; 0x80 ||| (address &&& 7) |]
    emit32 code offset

let private load (code: Code) (address: int) (offset: int) : unit =
    emit code [| 0x49; 0x8B; 0x80 ||| (address &&& 7) |]
    emit32 code offset

let private expectWord (code: Code) (number: int) (address: int) (offset: int) (value: int) : unit =
    load code address offset
    expect code number value

// ---- guests -----------------------------------------------------------------

let private memoryGuest () : byte[] =
    let code : Code = ResizeArray<byte> ()

    // Quotas. rbx = child scope, r15 = pages of the root scope at entry.
    call1 code 0 (Imm 0)
    compareImm code 8
    check code jge 1
    move code r15 (Reg rax)
    call2 code 1 (Imm 0) (Imm tooManyPages)
    expect code 2 -1
    call2 code 2 (Imm 0) (Imm tooManyPages)
    expect code 3 -1
    expectRootUsed code 4 0
    childScope code 5 (Imm 0) 4 rbx
    expectRootUsed code 6 4
    expectFree code 7 (Reg rbx) 4
    call2 code 2 (Reg rbx) (Imm 5)
    expect code 8 -1
    expectFree code 9 (Reg rbx) 4
    allocate code 10 (Reg rbx) 2 r12
    expectFree code 11 (Reg rbx) 2
    call2 code 2 (Reg rbx) (Imm 3)
    expect code 12 -1
    expectRootUsed code 13 4

    // r13 = both pages writable, r14 = read-only alias of the second one.
    map code 20 (Reg r12) 0 0 2 r13
    expectZero code 21 r13 2
    map code 22 (Reg r12) 8 1 -1 r14
    expectZero code 23 r14 1
    store code r13 0 0x11111111
    store code r13 4096 pattern
    store code r13 8184 (pattern + 1)
    expectWord code 24 r14 0 pattern
    expectWord code 25 r14 4088 (pattern + 1)
    expectWord code 26 r13 0 0x11111111

    // Refused mappings: no pages, past the grant, past the window.
    mapFails code 30 (Reg r12) 16 0 0
    mapFails code 31 (Reg r12) 16 1 2
    mapFails code 32 (Reg r12) 16 2 1
    mapFails code 33 (Reg r12) 4096 0 1
    mapFails code 34 (Reg r12) 4095 0 2
    // Unmap takes the start of a mapping, not a page inside one.
    call1 code 4 (Imm 1)
    expect code 35 -1
    call1 code 4 (Imm 100)
    expect code 36 -1

    // A dropped grant stays charged until its last alias is unmapped.
    succeed code 40 5 (Reg r12)
    mapFails code 41 (Reg r12) 16 0 1
    expectFree code 42 (Reg rbx) 2
    expectWord code 43 r14 0 pattern
    succeed code 44 4 (Imm 0)
    expectFree code 45 (Reg rbx) 2
    expectWord code 46 r14 4088 (pattern + 1)
    succeed code 47 4 (Imm 8)
    expectFree code 48 (Reg rbx) 4

    // Take the whole quota again: reused pages must be zero. Then withdraw the
    // grant after its creator reference was dropped.
    allocate code 50 (Reg rbx) 4 r12
    expectFree code 51 (Reg rbx) 0
    map code 52 (Reg r12) 0 0 4 r13
    expectZero code 53 r13 4
    store code r13 0 pattern
    store code r13 16376 pattern
    succeed code 54 5 (Reg r12)
    expectFree code 55 (Reg rbx) 0
    succeed code 56 6 (Reg r12)
    expectFree code 57 (Reg rbx) 4
    mapFails code 58 (Reg r12) 16 0 1

    // Withdraw a held grant. Mapping at the same index shows it was unmapped.
    allocate code 60 (Reg rbx) 1 r12
    map code 61 (Reg r12) 0 0 1 r13
    expectZero code 62 r13 1
    store code r13 0 pattern
    succeed code 63 6 (Reg r12)
    mapFails code 64 (Reg r12) 16 0 1
    expectFree code 65 (Reg rbx) 4

    // Revoking the child takes its grandchild (rbp) and both of their grants.
    allocate code 70 (Reg rbx) 2 r12
    map code 71 (Reg r12) 0 0 2 r13
    store code r13 0 pattern
    childScope code 72 (Reg rbx) 1 rbp
    expectFree code 73 (Reg rbx) 1
    call2 code 1 (Reg rbx) (Imm 2)
    expect code 74 -1
    allocate code 75 (Reg rbp) 1 r14
    expectFree code 76 (Reg rbp) 0
    call1 code 7 (Imm 0)
    expect code 77 -1
    expectRootUsed code 78 4
    succeed code 79 7 (Reg rbx)
    expectFree code 80 (Reg rbx) -1
    expectFree code 81 (Reg rbp) -1
    call2 code 2 (Reg rbx) (Imm 1)
    expect code 82 -1
    mapFails code 83 (Reg r12) 16 0 1
    mapFails code 84 (Reg r14) 16 0 1
    expectRootUsed code 85 0

    // The root scope can use the same index and pages again.
    allocate code 90 (Imm 0) 2 r12
    expectRootUsed code 91 2
    map code 92 (Reg r12) 0 0 2 r13
    expectZero code 93 r13 2
    succeed code 94 4 (Imm 0)
    expectRootUsed code 95 2
    succeed code 96 5 (Reg r12)
    expectRootUsed code 97 0
    exitWith code 0
    code.ToArray ()

type private Access =
    | ReadHeld
    | ReadWithdrawn
    | WriteReadOnly
    | Execute

// One access that may fault. ReadHeld is the control: it differs from
// ReadWithdrawn only in the withdrawal, and must exit with status 0.
let private accessGuest (access: Access) : byte[] =
    let code : Code = ResizeArray<byte> ()
    allocate code 1 (Imm 0) 1 r12
    map code 2 (Reg r12) 0 0 (match access with WriteReadOnly -> -1 | _ -> 1) r13
    expectWord code 3 r13 0 0
    match access with
    | ReadHeld -> load code r13 0
    | ReadWithdrawn ->
        succeed code 4 6 (Reg r12)
        load code r13 0
    | WriteReadOnly -> store code r13 0 pattern
    | Execute ->
        // ud2 on the page: #UD instead of #PF if it is executable.
        store code r13 0 0x0B0F
        emit code [| 0x41; 0xFF; 0xE5 |] // jmp r13
    exitWith code 0
    code.ToArray ()

// Hold a mapping and spin until cancelled.
let private spinningGuest () : byte[] =
    let code : Code = ResizeArray<byte> ()
    allocate code 1 (Imm 0) 2 r12
    map code 2 (Reg r12) 0 0 2 r13
    store code r13 0 pattern
    emit code [| 0xF3; 0x90; 0xEB; 0xFC |] // pause; jmp back
    code.ToArray ()

// ---- host -------------------------------------------------------------------

let private maxSteps = 20000
let private childPages = 112

let private failed (name: string) (reason: string) : bool =
    putS "ENV-MEMORY FAIL "
    putS name
    putS ": "
    putS reason
    nl ()
    false

let private hasBudget (root: Launch.Root) (pages: int) (threads: int) (children: int) : bool =
    let free = Launch.available root
    free.Pages = pages && free.Threads = threads && free.Children = children

let private startChild (gate: Ring3Gate) (parent: Launch.Root) (code: byte[]) : EnvProcess.Child option =
    let budget : Launch.Budget = { Pages = childPages; Threads = 1; Children = 0 }
    match Launch.derive parent budget [||] with
    | None -> None
    | Some root -> EnvProcess.start gate root code [||] noFrozenBuf

// Every child must return its whole budget, so the next one can start.
let private reclaimed (name: string) (parent: Launch.Root) : bool =
    if hasBudget parent 128 1 1 then true
    else
        let free = Launch.available parent
        putS "ENV-MEMORY free pages="; putd free.Pages
        putS " threads="; putd free.Threads
        putS " children="; putd free.Children
        nl ()
        failed name "budget not reclaimed"

// Run a guest to its end and compare how it ended.
let private runGuest (gate: Ring3Gate) (parent: Launch.Root) (name: string) (code: byte[])
                     (status: int) (fault: int) : bool =
    match startChild gate parent code with
    | None -> failed name "not started"
    | Some child ->
        let mutable live = true
        let mutable steps = 0
        while live && steps < maxSteps do
            live <- EnvProcess.step child
            steps <- steps + 1
            yield_ ()
        if live then
            EnvProcess.cancel child
            failed name "did not end"
        elif EnvProcess.status child <> status || EnvProcess.fault child <> fault then
            putS "ENV-MEMORY status="; putd (EnvProcess.status child)
            putS " fault="; putd (EnvProcess.fault child)
            nl ()
            failed name "unexpected end (a positive status is the failed check)"
        else reclaimed name parent

let private runCancelled (gate: Ring3Gate) (parent: Launch.Root) : bool =
    let name = "cancel"
    match startChild gate parent (spinningGuest ()) with
    | None -> failed name "not started"
    | Some child ->
        // Two memory calls, then a few slices of spinning.
        let mutable live = true
        let mutable steps = 0
        while live && steps < 16 do
            live <- EnvProcess.step child
            steps <- steps + 1
            yield_ ()
        let charged = hasBudget parent (128 - childPages) 0 0
        EnvProcess.cancel child
        if not live then
            putS "ENV-MEMORY status="; putd (EnvProcess.status child)
            putS " fault="; putd (EnvProcess.fault child)
            nl ()
            failed name "ended early"
        elif not charged then failed name "budget not charged while running"
        elif EnvProcess.step child then failed name "still live"
        elif EnvProcess.status child <> -1 || EnvProcess.fault child <> 0 then failed name "unexpected end"
        else reclaimed name parent

let private probe (gate: Ring3Gate) : bool =
    let budget : Launch.Budget = { Pages = 128; Threads = 1; Children = 1 }
    match Launch.root budget [||] with
    | None -> failed "setup" "no root"
    | Some parent ->
        let ok =
            runGuest gate parent "memory" (memoryGuest ()) 0 0
            && runGuest gate parent "read held" (accessGuest ReadHeld) 0 0
            && runGuest gate parent "read withdrawn" (accessGuest ReadWithdrawn) -1 14
            && runGuest gate parent "write read-only" (accessGuest WriteReadOnly) -1 14
            && runGuest gate parent "execute" (accessGuest Execute) -1 14
            && runCancelled gate parent
        Launch.revoke parent
        ok

/// Runs to completion in the calling process, which must be a scheduled BSP
/// process with a positive serial: it yields between the children's time slices.
let run (gate: Ring3Gate) : unit =
    if probe gate then putS "ENV-MEMORY PASS\n" else putS "ENV-MEMORY FAIL\n"
