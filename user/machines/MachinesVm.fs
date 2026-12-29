module MachinesVm

// Console virtual machines for the machine manager: one disposable machine,
// and one persistent machine if the boot composer granted a disk partition.
//
// The boot composer calls boot, binds the plan into the process that will own
// the machines, then releases its own copy. That process calls take, create and
// finally release. Until take, a plan holds only plain data, so it can be copied
// to another heap. Guests get no network, agent, host path or bridge.

open MachineProtocol

[<Literal>]
let private Held = 0    // this copy owns the disk labels
[<Literal>]
let private Moved = 1   // a child owns them, unless its spawn is reclaimed
[<Literal>]
let private Arrived = 2 // the child's copy, before take
[<Literal>]
let private Ready = 3
[<Literal>]
let private Closed = 4

[<Literal>]
let private MinRamMiB = 64

/// Top nibble of every assigned token. Boot tokens use 0x5, which shares this
/// bit, so compare the whole nibble. NT grants use 0x2 and 0x3.
[<Literal>]
let private AssignedToken = 0x4000000000000000L

[<Literal>]
let private Changed = "This machine has changed. Try again."
[<Literal>]
let private BlockedText = "The last run could not be confirmed as stopped. Restart the computer to use this machine."

type private Active =
    { Worker: HvManager.Instance
      Lease: HvDiskLease option }

type private Slot =
    { Name: string
      Title: string
      Disk: HvDiskGrant option // None: each run gets a private RAM disk
      Sectors: int64
      Identity: int64          // distinguishes one disk grant from another
      mutable Cpus: int
      mutable RamMiB: int
      mutable Epoch: int64     // 0 until the first budget edit, then only increases
      mutable Run: int         // increases on every launch
      mutable Active: Active option
      mutable Starting: bool
      /// Retirement was not confirmed, so an orphan may still own the disk and
      /// memory. Nothing clears this before a reboot.
      mutable Blocked: bool }

type Plan =
    private
        { Token: int64
          Boot: HvBootInput option
          mutable Problem: string
          mutable DiskProblem: string
          mutable Phase: int
          mutable Child: ProcIdentity
          mutable DiskLabel: int
          mutable Exclusions: int * int * int
          mutable Slots: Slot[] }

// ---- Boot composer ----------------------------------------------------------

/// Session only: positive, and disjoint from every assigned (0x4) and NT (0x2,
/// 0x3) token. It does not repeat across boots, so a saved pin cannot match a
/// machine nobody assigned a number to.
let private bootToken () : int64 =
    0x5000000000000000L ||| (int64 (cycles ()) &&& 0x0FFFFFFFFFFFFFFFL)

/// The assigned number, 0 if there is none, or -1 if it is malformed.
let private readGrant () : int64 =
    let file: int64 = hvFwcfgFile "opt/fsc/vm/grant"
    let size: int64 = file >>> 16
    if file = 0L then 0L
    elif size < 1L || size > 11L then -1L
    else
        fwcfgSel (int (file &&& 0xFFFFL))
        let last: int = int size - 1
        let mutable value: int64 = 0L
        let mutable valid: bool = true
        for i = 0 to last do
            let c: int = fwcfgByte ()
            if c >= 48 && c <= 57 then value <- value * 10L + int64 (c - 48)
            // One trailing NUL or newline is allowed.
            elif i = 0 || i <> last || (c <> 0 && c <> 10) then valid <- false
        if valid && value >= 1L && value <= 2147483647L then value else -1L

/// Boot composer only, since it reads fw_cfg. None if no guest was supplied.
let boot () : Plan option =
    if hvFwcfgFile "opt/fsc/vm/kernel" = 0L then None
    else
        let number: int64 = readGrant ()
        let token: int64 = if number > 0L then AssignedToken ||| number else bootToken ()
        let refused: string =
            if number < 0L then "invalid machine grant"
            elif hvHwVendor () = HV_NONE then "no hardware virtualization"
            else ""
        let media: HvBootInput option = if refused = "" then hvConsoleBoot () else None
        let problem: string =
            if refused = "" && media.IsNone then "guest boot media is invalid" else refused
        let label: int = if media.IsSome then hvDiskLabel "opt/fsc/vm/disk" else -1
        let exclusions: int * int * int =
            if label <= 0 then (-1, -1, -1)
            else
                let first: int = hvDiskLabel "opt/fsc/hv/disk"
                let second: int = hvDiskLabel "opt/fsc/hv/disk2"
                let cowBase: int = hvDiskLabel "opt/fsc/hv/cow-base"
                (first, second, cowBase)
        Some
            { Token = token
              Boot = media
              Problem = problem
              DiskProblem = ""
              Phase = Held
              Child = 0L<procidentity>
              DiskLabel = label
              Exclusions = exclusions
              Slots = [||] }

let private releaseLabels (plan: Plan) : unit =
    let label: int = plan.DiskLabel
    let exclusions: int * int * int = plan.Exclusions
    plan.DiskLabel <- -1
    plan.Exclusions <- (-1, -1, -1)
    hvDiskReleaseLabels (label, -1, -1)
    hvDiskReleaseLabels exclusions

/// Call while wiring the child's spawn, and give the child the result. None for
/// a plan that is present means the child gets no virtual machines. The spawn
/// can continue: this copy still owns everything, and release frees it.
let bind (plan: Plan option) (child: ProcIdentity) : Plan option =
    match plan with
    | Some p when p.Phase = Held ->
        let shared: bool =
            match p.Boot with
            | Some media -> hvShareBootMedia media.Media child
            | None -> true
        if not shared then None
        else
            p.Phase <- Moved
            p.Child <- child
            Some { p with Phase = Arrived; Child = 0L<procidentity> }
    | _ -> None

/// Undo a bind whose spawn failed. Call this before release. Does nothing if
/// the bind itself failed.
let reclaim (plan: Plan option) (child: ProcIdentity) : unit =
    match plan with
    | Some p when p.Phase = Moved && p.Child = child ->
        match p.Boot with
        | Some media -> hvReclaimBootMedia media.Media child
        | None -> ()
        p.Child <- 0L<procidentity>
        p.Phase <- Held
    | _ -> ()

/// The plan's grant token for the machine server. Always positive.
let grantToken (plan: Plan option) : int64 =
    match plan with
    | Some p -> p.Token
    | None -> bootToken ()

/// True if opt/fsc/vm/grant assigned a valid number, so that grantToken is the
/// same after a reboot, and the guest media is available. False once closed.
let durableGrant (plan: Plan option) : bool =
    match plan with
    | Some p ->
        (p.Token &&& 0x7000000000000000L) = AssignedToken && p.Boot.IsSome && p.Problem = "" && p.Phase <> Closed
    | None -> false

// ---- Owner: identity --------------------------------------------------------

let private mix (hash: int64) (value: int64) : int64 = (hash ^^^ value) * 0x100000001B3L

let private diskIdentity (label: int) (sectors: int64) : int64 =
    let p: KPtr = msgPayloadK label
    let mutable hash: int64 = mix 0x4BF29CE484222325L sectors
    if not (kIsNull p) then
        // Byte 0 is the length.
        for i = 0 to kRd8 p 0<bytes> do
            hash <- mix hash (int64 (kRd8 p (i * 1<bytes>)))
    hash

/// A function of the grant, the budget and its edits. Until the first edit it
/// survives a reboot with the same configuration. Restoring an earlier budget
/// does not restore its generation. Starting or stopping does not change it.
let private generationOf (media: HvBootInput) (slot: Slot) : int64 =
    let grant: int64 = mix (mix slot.Identity (int64 media.CpuCount)) (int64 media.RamMiB)
    let budget: int64 = mix (mix grant (int64 slot.Cpus)) (int64 slot.RamMiB)
    let hash: int64 = mix budget slot.Epoch &&& 0x7FFFFFFFFFFFFFFFL
    if hash = 0L then 1L else hash

// ---- Owner: lifecycle -------------------------------------------------------

let private newSlot (media: HvBootInput) (name: string) (title: string) (disk: HvDiskGrant option)
                    (sectors: int64) (identity: int64) : Slot =
    { Name = name
      Title = title
      Disk = disk
      Sectors = sectors
      Identity = identity
      Cpus = media.CpuCount
      RamMiB = media.RamMiB
      Epoch = 0L
      Run = 0
      Active = None
      Starting = false
      Blocked = false }

/// Call once in the bound child, before create. Can wait for the storage scan.
/// The disk is resolved here only; later runs reuse the same grant.
let take (plan: Plan option) : unit =
    match plan with
    | Some p when p.Phase = Arrived ->
        match p.Boot with
        | None -> p.Phase <- Ready
        | Some media when not (hvTakeBootMedia media.Media) ->
            releaseLabels p
            hvReleaseBootMedia media.Media
            p.Problem <- "guest boot media was not received"
            p.Phase <- Closed
        | Some media ->
            let disposable: Slot = newSlot media "disposable" "Disposable machine" None 0L 0x4BF29CE484222325L
            let disk: HvDiskGrant option =
                if p.DiskLabel > 0 then hvConsoleDisk p.DiskLabel p.Exclusions else None
            // A disk that was asked for but refused is reported. It is never
            // replaced by a RAM disk under the persistent machine's name.
            match disk with
            | Some grant when hvConsoleSectors grant > 0L ->
                let sectors: int64 = hvConsoleSectors grant
                let persistent: Slot =
                    newSlot media "persistent" "Persistent machine" disk sectors (diskIdentity p.DiskLabel sectors)
                p.Slots <- [| disposable; persistent |]
            | _ ->
                if p.DiskLabel <> -1 then p.DiskProblem <- "persistent disk unavailable"
                p.Slots <- [| disposable |]
            releaseLabels p
            p.Phase <- Ready
    | _ -> ()

let private block (slot: Slot) : unit =
    slot.Blocked <- true
    putS "[VM] retirement not confirmed; machine blocked: "
    putS slot.Name
    nl ()

let private closeLease (lease: HvDiskLease option) : bool =
    match lease with
    | Some disk -> hvDiskClose disk
    | None -> true

/// Stop the worker, then its disk. True once both are known to have retired.
let private retire (slot: Slot) : bool =
    match slot.Active with
    | None -> not slot.Blocked
    | Some active ->
        slot.Active <- None
        let stopped: bool = HvManager.stopInstance active.Worker
        // Close the disk even if the worker did not confirm: it cuts off its I/O.
        let closed: bool = closeLease active.Lease
        if stopped && closed then putS "[VM] stopped\n"
        else block slot
        stopped && closed

/// Stop every machine and drop everything this copy owns. Idempotent. After a
/// bind, the original copy leaves the child's labels alone.
let release (plan: Plan option) : unit =
    match plan with
    | Some p when p.Phase <> Closed ->
        let moved: bool = p.Phase = Moved
        // First, so that callbacks already handed out do nothing.
        p.Phase <- Closed
        for i = 0 to p.Slots.Length - 1 do retire p.Slots.[i] |> ignore
        if not moved then releaseLabels p
        match p.Boot with
        | Some media -> hvReleaseBootMedia media.Media
        | None -> ()
    | _ -> ()

let private observe (slot: Slot) : int =
    match slot.Active with
    | Some active -> HvManager.consoleState active.Worker
    | None -> vmVacant

/// Runs once the console window exists. startConsole consumes the port only on
/// success. On Error, openWindow closes it.
let private launch (plan: Plan) (media: HvBootInput) (slot: Slot) (run: int) (port: GpuPort) : Result<string, string> =
    if plan.Phase <> Ready || slot.Run <> run || not slot.Starting || slot.Active.IsSome || slot.Blocked then
        Error Changed
    else
        let lease: HvDiskLease option = Option.bind hvDiskOpen slot.Disk
        if slot.Disk.IsSome && lease.IsNone then
            // A failed open does not say whether its provider retired.
            block slot
            Error ("The disk could not be opened. " + BlockedText)
        else
            let config: HvBootInput = { media with CpuCount = slot.Cpus; RamMiB = slot.RamMiB }
            match HvManager.startConsole config lease port with
            | Error reusable ->
                let closed: bool = closeLease lease
                if reusable && closed then Error "The machine did not start."
                else
                    block slot
                    Error ("The machine did not start. " + BlockedText)
            | Ok worker ->
                slot.Active <- Some { Worker = worker; Lease = lease }
                putS "[VM] started\n"
                if plan.Phase = Ready then Ok (slot.Title + " started.")
                else
                    // Released while the worker was starting.
                    retire slot |> ignore
                    Error "Virtual machines have been closed."

type private OpenWindow = string -> int -> int -> (GpuPort -> Result<string, string>) -> Result<string, string>

let private start (plan: Plan) (media: HvBootInput) (openWindow: OpenWindow) (slot: Slot) : Result<string, string> =
    let state: int = observe slot
    if slot.Blocked then Error BlockedText
    elif slot.Starting then Error "This machine is already starting."
    // The guest shut itself down. Finish that run before a new one.
    elif (state = vmStopped || state = vmExited) && not (retire slot) then Error BlockedText
    elif slot.Active.IsSome then
        if state = vmRunning || state = vmSuspended || state = vmStopping then
            Error "This machine is already running, and its console belongs to that run."
        else Error "This machine has failed. Stop it before starting it again."
    else
        let mutable cpus: int = slot.Cpus
        let mutable ram: int = slot.RamMiB
        for i = 0 to plan.Slots.Length - 1 do
            let other: Slot = plan.Slots.[i]
            // A blocked machine may still be using its share.
            if other.Name <> slot.Name && (other.Active.IsSome || other.Starting || other.Blocked) then
                cpus <- cpus + other.Cpus
                ram <- ram + other.RamMiB
        if cpus > media.CpuCount || ram > media.RamMiB then
            Error ("The machines share " + string media.CpuCount + " vCPUs and " + string media.RamMiB
                   + " MiB. Stop the other machine or lower a budget.")
        else
            slot.Run <- slot.Run + 1
            slot.Starting <- true
            let run: int = slot.Run
            // The window has the size of the guest's display.
            let result: Result<string, string> =
                openWindow slot.Title (media.GpuMode &&& 0xFFFF) (media.GpuMode >>> 16)
                    (fun (port: GpuPort) -> launch plan media slot run port)
            slot.Starting <- false
            result

let private stop (slot: Slot) : Result<string, string> =
    if slot.Active.IsNone then Error "This machine is not running."
    elif retire slot then Ok (slot.Title + " stopped.")
    else Error BlockedText

/// A short unsigned decimal, or -1.
let private smallDecimal (text: string) : int =
    if text.Length < 1 || text.Length > 6 then -1
    else
        let mutable value: int = 0
        let mutable valid: bool = true
        for i = 0 to text.Length - 1 do
            let digit: int = int text.[i] - 48
            if digit < 0 || digit > 9 then valid <- false
            elif valid then value <- value * 10 + digit
        if valid then value else -1

let private setBudget (media: HvBootInput) (slot: Slot) (values: string[]) : Result<string, string> =
    if slot.Blocked then Error BlockedText
    elif slot.Active.IsSome || slot.Starting then Error "Stop this machine first."
    elif values.Length <> 2 then Error "Invalid request."
    else
        let cpus: int = smallDecimal values.[0]
        let ram: int = smallDecimal values.[1]
        if cpus < 1 || cpus > media.CpuCount then
            Error ("vCPUs must be from 1 to " + string media.CpuCount + ".")
        elif ram < MinRamMiB || ram > media.RamMiB || ram % 2 <> 0 then
            Error ("Memory must be an even number of MiB from " + string MinRamMiB + " to " + string media.RamMiB + ".")
        else
            slot.Cpus <- cpus
            slot.RamMiB <- ram
            // Strictly increasing, even if the counter is not. The counter keeps
            // a pin saved after an edit from matching an edit in a later boot.
            let now: int64 = int64 (cycles ())
            slot.Epoch <- if now > slot.Epoch then now else slot.Epoch + 1L
            Ok "Budget saved until the computer restarts."

// ---- Owner: provider --------------------------------------------------------

let private stateText (slot: Slot) (state: int) : string =
    if slot.Blocked then "Unavailable until restart"
    elif slot.Starting then "Starting"
    elif slot.Active.IsNone then "Stopped"
    elif state = vmRunning then "Running"
    elif state = vmSuspended then "Paused"
    elif state = vmStopping then "Shutting down"
    elif state = vmStopped || state = vmExited then "Exited"
    elif state = vmCrashed then "Crashed"
    else "Failed"

let private sizeText (sectors: int64) : string =
    let mib: int64 = sectors / 2048L
    if mib >= 1024L && mib % 1024L = 0L then string (mib / 1024L) + " GiB" else string mib + " MiB"

let private detailText (media: HvBootInput) (slot: Slot) : string =
    let disk: string =
        if slot.Disk.IsSome then "Persistent disk, " + sizeText slot.Sectors + "."
        else "Private 8 MiB RAM disk, new for each run and erased afterwards."
    string slot.Cpus + " of " + string media.CpuCount + " vCPUs, "
    + string slot.RamMiB + " of " + string media.RamMiB + " MiB memory. " + disk + " No network."

let private numberField (key: string) (label: string) (value: int) (low: int) (high: int) : Field =
    { Key = key
      Label = label
      Kind = Number
      Value = string value
      Choices = [||]
      Min = low
      Max = high }

let private describe (plan: Plan) (media: HvBootInput) (openWindow: OpenWindow) (slot: Slot) : Instance =
    let state: int = observe slot
    let generation: int64 = generationOf media slot
    let run: int = slot.Run
    // An offer is good only for the configuration and run it was made for.
    let current (work: unit -> Result<string, string>) : Result<string, string> =
        if plan.Phase <> Ready then Error "Virtual machines have been closed."
        elif slot.Run <> run || generationOf media slot <> generation then Error Changed
        else work ()
    let action (label: string) (detail: string) (destructive: bool) (fields: Field[])
               (work: string[] -> Result<string, string>) : Action =
        { Label = label
          Detail = detail
          Section = "Overview"
          Destructive = destructive
          Fields = fields
          Invoke = fun (values: string[]) -> current (fun () -> work values) }
    let actions: Action[] =
        if slot.Blocked || slot.Starting then [||]
        elif slot.Active.IsSome then
            let detail: string =
                if slot.Disk.IsSome then "Power off at once. Unsaved work in the guest is lost."
                else "Power off at once and erase everything in this machine."
            [| action "Stop" detail true [||] (fun (_: string[]) -> stop slot) |]
        else
            [| action "Start" "Start this machine and open its console" false [||]
                   (fun (_: string[]) -> start plan media openWindow slot)
               action "Set budget" "Applies until the computer restarts. Existing pins for this machine stop working." false
                   [| numberField "vcpus" "vCPUs" slot.Cpus 1 media.CpuCount
                      numberField "ram-mib" "Memory (MiB, even)" slot.RamMiB MinRamMiB media.RamMiB |]
                   (fun (values: string[]) -> setBudget media slot values) |]
    let console: Entry =
        { Id = "console"
          Label = "Console"
          Detail = "Starts the machine if it is stopped"
          Pinnable = true
          Open = fun () -> current (fun () -> start plan media openWindow slot) }
    { Id = slot.Name
      Generation = generation
      Label = slot.Title
      Mode = if slot.Disk.IsSome then "Persistent" else "Disposable"
      State = stateText slot state
      Mark = ""
      Detail = detailText media slot
      Actions = actions
      Entries = [| console |] }

/// Call after take, in the same process. openWindow must close the port if its
/// callback returns Error. Listing the machines asks each running guest's worker
/// for its state, so it can block for as long as HvManager.consoleState.
let create (plan: Plan option) (openWindow: string -> int -> int -> (GpuPort -> Result<string, string>) -> Result<string, string>)
           : MachineProtocol.Provider =
    let label: string =
        match plan with
        | None -> "Virtual machines (unavailable: no guest supplied)"
        | Some p ->
            if p.Problem <> "" then "Virtual machines (unavailable: " + p.Problem + ")"
            elif p.Phase <> Ready then "Virtual machines (unavailable: not ready)"
            elif p.DiskProblem <> "" then "Virtual machines (" + p.DiskProblem + ")"
            else "Virtual machines"
    { Label = label
      Actions = fun () -> [||]
      Instances = fun () ->
          match plan with
          | Some p when p.Phase = Ready ->
              match p.Boot with
              | Some media -> Array.map (describe p media openWindow) p.Slots
              | None -> [||]
          | _ -> [||] }
