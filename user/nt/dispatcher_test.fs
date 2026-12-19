module NtDispatcherTest

open NtStatus
open NtDispatcher
open Units

let private poll state peer waitAll targets now =
    beginWait state peer waitAll targets now now

let private mutants () : int =
    let state = newDispatcher 3 3
    let owner = registerPeer state
    let waiter = registerPeer state
    let observer = registerPeer state
    let first = (createMutant state owner).ObjectId
    let second = (createMutant state owner).ObjectId
    let event = (createEvent state false false).ObjectId
    let one = [| first |]
    if poll state owner false one 0L<us> <> success then 1
    elif releaseMutant state waiter first 0L<us> <> mutantNotOwned then 2
    elif beginWait state waiter true [| first; second |] 0L<us> infiniteDeadline <> pending then 3
    elif releaseMutant state owner first 1L<us> <> success then 4
    elif takeWait state waiter 1L<us> <> pending || poll state observer false one 1L<us> <> timeout then 5
    elif beginWait state owner false [| event |] 1L<us> infiniteDeadline <> pending then 6
    else
        peerDied state owner 2L<us>
        if takeWait state waiter 2L<us> <> abandonedWait then 7
        elif poll state observer false one 2L<us> <> timeout then 8
        elif releaseMutant state waiter first 2L<us> <> success || releaseMutant state waiter first 2L<us> <> mutantNotOwned then 9
        elif poll state observer false one 2L<us> <> success then 10
        elif releaseMutant state waiter second 2L<us> <> success || poll state observer false [| second |] 2L<us> <> success then 11
        elif setEvent state event 3L<us> <> success || poll state observer false [| event |] 3L<us> <> success then 12
        else
            let replacement = registerPeer state
            peerDied state owner 3L<us>
            if takeWait state owner 3L<us> <> invalidHandle || poll state replacement false [| event |] 3L<us> <> timeout then 13
            elif (createMutant state owner).Status <> invalidHandle then 14
            else 0

let private indexedResults () : int =
    let state = newDispatcher 4 2
    let owner = registerPeer state
    let waiter = registerPeer state
    let dormant = (createEvent state false false).ObjectId
    let ready = (createEvent state false true).ObjectId
    let manual = (createEvent state true true).ObjectId
    let mutant = (createMutant state owner).ObjectId
    peerDied state owner 0L<us>
    if poll state waiter false [| dormant; ready; ready; manual |] 0L<us> <> 1<status> then 15
    elif poll state waiter true [| mutant; dormant |] 0L<us> <> timeout then 65
    elif poll state waiter false [| ready; dormant; mutant |] 0L<us> <> 130<status> then 16
    elif poll state waiter false [| manual; mutant |] 0L<us> <> success then 17
    elif poll state waiter false [| dormant; manual |] 0L<us> <> 1<status> then 18
    elif resetEvent state manual <> success || poll state waiter false [| manual |] 0L<us> <> timeout then 19
    else 0

let private semaphores () : int =
    let state = newDispatcher 1 2
    let a = registerPeer state
    let b = registerPeer state
    let atLimit = (createSemaphore state 0x7FFFFFFF 0x7FFFFFFF).ObjectId
    if (releaseSemaphore state atLimit 1 0L<us>).Status <> semaphoreLimitExceeded then 20
    elif (releaseSemaphore state atLimit 0 0L<us>).Status <> invalidParameter then 21
    elif poll state a false [| atLimit |] 0L<us> <> success then 22
    else
        let restored = releaseSemaphore state atLimit 1 0L<us>
        if restored.Status <> success || restored.PreviousCount <> 0x7FFFFFFE then 23
        elif closeObject state atLimit 0L<us> <> success then 24
        elif (createSemaphore state 2 1).Status <> invalidParameter then 25
        else
            let sem = (createSemaphore state 0 2).ObjectId
            let targets = [| sem |]
            if beginWait state a false targets 0L<us> infiniteDeadline <> pending then 26
            elif beginWait state b false targets 0L<us> infiniteDeadline <> pending then 27
            else
                let released = releaseSemaphore state sem 1 1L<us>
                let first = takeWait state a 1L<us>
                let second = takeWait state b 1L<us>
                if released.Status <> success || released.PreviousCount <> 0 then 28
                elif not ((first = success && second = pending) || (first = pending && second = success)) then 29
                elif (releaseSemaphore state sem 2 2L<us>).Status <> success then 30
                else
                    let waiting = if first = pending then a else b
                    if takeWait state waiting 2L<us> <> success || poll state a false targets 2L<us> <> success then 31
                    elif poll state b false targets 2L<us> <> timeout then 32
                    else 0

let private atomicWaitAll () : int =
    let state = newDispatcher 4 2
    let waiter = registerPeer state
    let observer = registerPeer state
    let auto = (createEvent state false true).ObjectId
    let manual = (createEvent state true false).ObjectId
    let sem = (createSemaphore state 1 1).ObjectId
    let mutant = (createMutant state noPeer).ObjectId
    let all = [| auto; sem; mutant; manual |]
    if poll state waiter true [| auto; auto |] 0L<us> <> -1073741776<status> then 33
    elif poll state waiter false [| auto; 0<objectId> |] 0L<us> <> invalidHandle then 34
    elif poll state waiter true [| auto; auto; 0<objectId> |] 0L<us> <> invalidHandle then 66
    elif poll state waiter true [||] 0L<us> <> invalidWaitCount then 35
    elif poll state waiter false (Array.zeroCreate 65) 0L<us> <> invalidWaitCount then 67
    elif poll state waiter true all 0L<us> <> timeout then 36
    elif poll state observer false [| auto |] 0L<us> <> success then 37
    elif poll state observer false [| sem |] 0L<us> <> success then 38
    elif poll state observer false [| mutant |] 0L<us> <> success then 39
    elif beginWait state waiter true all 0L<us> infiniteDeadline <> pending then 40
    elif setEvent state auto 1L<us> <> success || setEvent state manual 1L<us> <> success then 41
    elif (releaseSemaphore state sem 1 2L<us>).Status <> success || takeWait state waiter 2L<us> <> pending then 42
    elif releaseMutant state observer mutant 3L<us> <> success || takeWait state waiter 3L<us> <> success then 43
    elif poll state observer false [| auto; sem; mutant |] 3L<us> <> timeout then 44
    elif poll state observer false [| manual |] 3L<us> <> success || poll state observer false [| manual |] 3L<us> <> success then 45
    else 0

let private completion () : int =
    let state = newDispatcher 2 2
    let waiter = registerPeer state
    let competitor = registerPeer state
    let target = (createEvent state false false).ObjectId
    let other = (createEvent state false false).ObjectId
    let targets = [| target |]
    if beginWait state waiter false targets 0L<us> 10L<us> <> pending then 46
    elif beginWait state waiter false [| other |] 0L<us> infiniteDeadline <> invalidParameter then 47
    else
        targets.[0] <- other
        if setEvent state target 9L<us> <> success || takeWait state waiter 20L<us> <> success then 48
        elif takeWait state waiter 20L<us> <> invalidParameter then 49
        elif beginWait state waiter false [| target |] 20L<us> 21L<us> <> pending then 50
        elif beginWait state competitor false [| target |] 20L<us> infiniteDeadline <> pending then 51
        elif setEvent state target 21L<us> <> success || takeWait state competitor 21L<us> <> success then 52
        elif takeWait state waiter 21L<us> <> timeout then 53
        elif beginWait state waiter false targets 21L<us> infiniteDeadline <> pending then 54
        elif cancelWait state waiter 22L<us> <> success then 55
        elif setEvent state other 22L<us> <> success || takeWait state waiter 22L<us> <> cancelled then 56
        elif beginWait state competitor false targets 22L<us> 22L<us> <> success then 57
        elif beginWait state waiter false targets 22L<us> 23L<us> <> pending then 58
        else
            tick state 23L<us>
            if cancelWait state waiter 23L<us> <> invalidParameter then 68
            elif takeWait state waiter 23L<us> <> timeout then 59
            elif beginWait state waiter false targets 23L<us> infiniteDeadline <> pending then 60
            elif closeObject state other 23L<us> <> success then 61
            else
                let replacement = (createEvent state false true).ObjectId
                if takeWait state waiter 23L<us> <> invalidHandle then 62
                elif setEvent state other 23L<us> <> invalidHandle then 63
                elif beginWait state waiter false [| replacement |] 23L<us> 23L<us> <> success then 64
                else 0

let private eventWake () : int =
    let state = newDispatcher 2 2
    let a = registerPeer state
    let b = registerPeer state
    let auto = (createEvent state false false).ObjectId
    let manual = (createEvent state true false).ObjectId
    let targets = [| auto; manual |]
    if beginWait state a false targets 0L<us> infiniteDeadline <> pending then 69
    elif beginWait state b false targets 0L<us> infiniteDeadline <> pending then 70
    elif setEvent state auto 1L<us> <> success then 71
    else
        let first = takeWait state a 1L<us>
        let second = takeWait state b 1L<us>
        if not ((first = success && second = pending) || (first = pending && second = success)) then 72
        else
            let completed = if first = success then a else b
            let waiting = if first = pending then a else b
            if beginWait state completed false targets 1L<us> infiniteDeadline <> pending then 73
            elif setEvent state manual 2L<us> <> success || resetEvent state manual <> success then 74
            elif takeWait state completed 2L<us> <> 1<status> || takeWait state waiting 2L<us> <> 1<status> then 75
            elif setEvent state auto 3L<us> <> success || setEvent state auto 3L<us> <> success then 76
            elif poll state a false targets 3L<us> <> success || poll state b false targets 3L<us> <> timeout then 77
            else 0

let check () : int =
    let result = mutants ()
    if result <> 0 then result
    else
        let result = indexedResults ()
        if result <> 0 then result
        else
            let result = semaphores ()
            if result <> 0 then result
            else
                let result = atomicWaitAll ()
                if result <> 0 then result
                else
                    let result = completion ()
                    if result <> 0 then result else eventWake ()
