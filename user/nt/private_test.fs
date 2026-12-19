module NtPrivateTest

open Units
open Page
open NtStatus
open NtPrivate

let private baseAddress : UserVa = 0x8000100000L<userva>
let private address i = baseAddress + int64 (i * pageBytes) * 1L<userva>
let private reserveCommit = memReserve ||| memCommit

let private rejected (code: int<status>) (struct (status, plan): struct (int<status> * Plan option)) : bool =
    match plan with
    | None -> status = code
    | Some _ -> false

let private accepted (struct (status, plan): struct (int<status> * Plan option)) : Plan =
    match plan with
    | Some p when status = success -> p
    | _ -> failwith "private arena refused a valid operation"

let private change (plan: Plan) (offset: int) va before after : bool =
    let p = planPage plan offset
    p.Address = va && p.Before = before && p.After = after

let private lifecycle () : int =
    let arena = newArena ()
    let reserve = accepted (planAllocate arena 0L<userva> (2 * pageBytes + 1<bytes>) memReserve pageReadWrite)
    if planBase reserve <> baseAddress || planSize reserve <> 3 * pageBytes || planPages reserve <> 3 ||
       not (change reserve 0 baseAddress 0 0 && change reserve 2 (address 2) 0 0) then 1
    elif not (rejected conflictingAddresses (planAllocate arena baseAddress pageBytes memCommit pageReadWrite)) then 2
    elif not (apply arena reserve) then 3
    else
        // Abandon one plan, as the host does when backing allocation fails.
        let discarded = accepted (planAllocate arena (address 1) pageBytes memCommit pageReadWrite)
        if not (change discarded 0 (address 1) 0 pageReadWrite) ||
           not (rejected notCommitted (planProtect arena (address 1) pageBytes pageReadOnly)) then 4
        else
            let commit = accepted (planAllocate arena (address 1) pageBytes memCommit pageReadWrite)
            if not (apply arena commit) then 5
            else
                let crossPage = address 1 - 1L<userva>
                let mixed = accepted (planAllocate arena crossPage 2<bytes> memCommit pageReadOnly)
                if planBase mixed <> baseAddress || planSize mixed <> 2 * pageBytes ||
                   not (change mixed 0 baseAddress 0 pageReadOnly && change mixed 1 (address 1) pageReadWrite pageReadWrite) then 6
                elif not (apply arena mixed) ||
                     not (rejected notCommitted (planProtect arena baseAddress (3 * pageBytes) pageReadOnly)) then 7
                else
                    let protect = accepted (planProtect arena crossPage 2<bytes> pageReadOnly)
                    if planOldProtection protect <> pageReadOnly ||
                       not (change protect 0 baseAddress pageReadOnly pageReadOnly &&
                            change protect 1 (address 1) pageReadWrite pageReadOnly) then 8
                    elif not (apply arena protect) then 9
                    elif not (rejected freeVmNotAtBase (planRelease arena (address 1) 0<bytes>)) ||
                         not (rejected invalidParameter (planRelease arena baseAddress pageBytes)) then 10
                    else
                        let release = accepted (planRelease arena baseAddress 0<bytes>)
                        if planSize release <> 3 * pageBytes ||
                           not (change release 0 baseAddress pageReadOnly 0 && change release 1 (address 1) pageReadOnly 0 &&
                                change release 2 (address 2) 0 0) then 11
                        elif not (apply arena release) ||
                             not (rejected memoryNotAllocated (planRelease arena baseAddress 0<bytes>)) then 12
                        else
                            let reuse = accepted (planAllocate arena 0L<userva> pageBytes reserveCommit pageReadWrite)
                            if not (change reuse 0 baseAddress 0 pageReadWrite) then 13 else 0

let private selection () : int =
    let arena = newArena ()
    let last = address (arenaPages - 1)
    let full = accepted (planAllocate arena 0L<userva> arenaSize reserveCommit pageReadWrite)
    if not (apply arena full) || not (rejected noResources (planAllocate arena 0L<userva> pageBytes memReserve pageReadWrite)) then 14
    else
        let protect = accepted (planProtect arena (address 1) (arenaSize - pageBytes) pageReadOnly)
        if not (change protect (arenaPages - 2) last pageReadWrite pageReadOnly) || not (apply arena protect) then 15
        else
            let release = accepted (planRelease arena baseAddress 0<bytes>)
            if planPages release <> arenaPages || not (change release 0 baseAddress pageReadWrite 0 && change release (arenaPages - 1) last pageReadOnly 0) ||
               not (apply arena release) then 16
            else
                let zero = accepted (planAllocate arena baseAddress pageBytes reserveCommit pageReadWrite)
                if not (apply arena zero) then 17
                else
                    let two = accepted (planAllocate arena (address 2) pageBytes reserveCommit pageReadWrite)
                    if not (apply arena two) then 18
                    elif not (rejected conflictingAddresses (planAllocate arena (address 1) (2 * pageBytes) memReserve pageReadWrite)) then 19
                    else
                        let fit = accepted (planAllocate arena 0L<userva> (2 * pageBytes) reserveCommit pageReadOnly)
                        if planBase fit <> address 3 || not (apply arena fit) then 20
                        elif not (rejected conflictingAddresses (planAllocate arena (address 2) (2 * pageBytes) memCommit pageReadOnly)) ||
                             not (rejected conflictingAddresses (planProtect arena (address 2) (2 * pageBytes) pageReadOnly)) then 21
                        else
                            let hole = accepted (planAllocate arena 0L<userva> pageBytes memReserve pageReadOnly)
                            if planBase hole <> address 1 then 22 else 0

let private isolation () : int =
    let one = newArena ()
    let two = newArena ()
    let first = accepted (planAllocate one 0L<userva> pageBytes reserveCommit pageReadWrite)
    let stale = accepted (planAllocate one (address 1) pageBytes memReserve pageReadWrite)
    if canApply two first || apply two first || not (apply one first) then 23
    elif canApply one first || apply one first || canApply one stale || apply one stale then 24
    elif not (rejected memoryNotAllocated (planRelease one (address 1) 0<bytes>)) ||
         not (rejected memoryNotAllocated (planRelease two baseAddress 0<bytes>)) then 25
    else
        let second = accepted (planAllocate two 0L<userva> pageBytes reserveCommit pageReadOnly)
        if not (apply two second) then 26
        else
            let left = accepted (planRelease one baseAddress 0<bytes>)
            let right = accepted (planRelease two baseAddress 0<bytes>)
            if not (change left 0 baseAddress pageReadWrite 0 && change right 0 baseAddress pageReadOnly 0) then 27 else 0

let private validation () : int =
    let arena = newArena ()
    if not (rejected invalidParameter (planAllocate arena (baseAddress - 1L<userva>) pageBytes memReserve pageReadWrite)) ||
       not (rejected invalidParameter (planAllocate arena (baseAddress + 1L<userva>) pageBytes memReserve pageReadWrite)) ||
       not (rejected invalidParameter (planAllocate arena (address arenaPages) 1<bytes> memReserve pageReadWrite)) ||
       not (rejected invalidParameter (planAllocate arena (address (arenaPages - 1)) (pageBytes + 1<bytes>) memReserve pageReadWrite)) ||
       not (rejected invalidParameter (planAllocate arena -9223372036854775808L<userva> 1<bytes> memCommit pageReadWrite)) ||
       not (rejected invalidParameter (planAllocate arena 9223372036854775807L<userva> 1<bytes> memCommit pageReadWrite)) ||
       not (rejected invalidParameter (planAllocate arena 0L<userva> 2147483647<bytes> memReserve pageReadWrite)) then 28
    elif not (rejected invalidParameter (planAllocate arena 0L<userva> 0<bytes> memReserve pageReadWrite)) ||
         not (rejected invalidParameter (planAllocate arena 0L<userva> -1<bytes> memReserve pageReadWrite)) ||
         not (rejected invalidParameter (planAllocate arena 0L<userva> pageBytes memCommit pageReadWrite)) ||
         not (rejected invalidParameter (planAllocate arena 0L<userva> pageBytes (memReserve ||| 0x100000) pageReadWrite)) then 29
    elif not (rejected accessDenied (planAllocate arena 0L<userva> pageBytes reserveCommit 0x20)) ||
         not (rejected invalidPageProtection (planAllocate arena 0L<userva> pageBytes reserveCommit 0x40)) ||
         not (rejected invalidPageProtection (planAllocate arena 0L<userva> pageBytes memReserve (pageReadWrite ||| 0x100))) then 30
    else
        let data = accepted (planAllocate arena baseAddress pageBytes reserveCommit pageReadWrite)
        if not (apply arena data) then 31
        elif not (rejected accessDenied (planProtect arena baseAddress pageBytes 0x10)) ||
             not (rejected accessDenied (planProtect arena baseAddress pageBytes 0x20)) ||
             not (rejected invalidPageProtection (planProtect arena baseAddress pageBytes 0x40)) ||
             not (rejected invalidPageProtection (planProtect arena baseAddress pageBytes 0x01)) then 32
        else
            let intact = accepted (planProtect arena baseAddress pageBytes pageReadOnly)
            if not (change intact 0 baseAddress pageReadWrite pageReadOnly) then 33 else 0

let private movableHandles () =
    let arena = desktopArena ()
    let reserve = accepted (planAllocate arena 0L<userva> (65535 * 16<bytes>) memReserve pageReadWrite)
    let first = planBase reserve
    let last = first + 255L * 4096L<userva>
    if needsMapping reserve || not (apply arena reserve) then 34
    elif not (rejected invalidParameter (planAllocate arena baseAddress pageBytes memReserve pageReadWrite)) then 35
    else
        let commit = accepted (planAllocate arena last pageBytes memCommit pageReadWrite)
        if not (needsMapping commit && apply arena commit) then 36
        else
            let release = accepted (planRelease arena first 0<bytes>)
            if not (change release 0 first 0 0 && change release 255 last pageReadWrite 0) then 37
            elif not (apply arena release) || not (change commit 0 last 0 pageReadWrite) then 38
            else 0

let check () : int =
    let a = lifecycle ()
    if a <> 0 then a
    else
        let b = selection ()
        if b <> 0 then b
        else
            let c = isolation ()
            if c <> 0 then c
            else
                let result = validation ()
                if result <> 0 then result else movableHandles ()
