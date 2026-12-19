module NtObjectsTest

open NtStatus
open NtObjects

let private failedWith (result: EventResult) (expected: int<status>) : bool =
    result.Status = expected && result.Handle = 0<handle>

let private names () : int =
    let directory = newDirectory 2
    let owner = newSession true directory 2 eventRights
    let observer = newSession true directory 2 eventRights
    let supplied = [| 65uy; 0uy; 0uy; 0uy; 66uy; 0uy |]
    let original = [| 65uy; 0uy; 0uy; 0uy; 66uy; 0uy |]
    let shorter = [| 65uy; 0uy |]
    let differentCase = [| 97uy; 0uy; 0uy; 0uy; 66uy; 0uy |]
    let created = createEvent owner supplied eventRights true true false
    supplied.[0] <- 67uy
    if not (failedWith (createEvent owner [||] eventRights false false false) invalidParameter) then 1
    elif not (failedWith (openEvent observer [| 65uy |] eventRights) invalidParameter) then 2
    elif created.Status <> success then 3
    elif not (failedWith (openEvent observer supplied eventRights) nameNotFound) then 4
    elif not (failedWith (openEvent observer shorter eventRights) nameNotFound) then 5
    elif not (failedWith (openEvent observer differentCase eventRights) nameNotFound) then 6
    elif not (failedWith (createEvent owner original eventRights false false false) nameCollision) then 7
    else
        let shared = createEvent observer original synchronize false false true
        if shared.Status <> nameExists then 8
        elif pollEvent observer shared.Handle <> success || pollEvent observer shared.Handle <> success then 9
        else
            let isolated = newSession true (newDirectory 1) 1 eventRights
            if not (failedWith (openEvent isolated original eventRights) nameNotFound) then 10 else 0

let private accessAndSignal () : int =
    let directory = newDirectory 1
    let owner = newSession true directory 2 eventRights
    let limited = newSession true directory 1 modify
    let name = [| 65uy; 0uy |]
    let waiting = createEvent owner name synchronize false false false
    if waiting.Status <> success then 11
    elif not (failedWith (openEvent limited name synchronize) accessDenied) then 12
    elif not (failedWith (createEvent limited name eventRights true true true) accessDenied) then 13
    elif not (failedWith (openEvent owner name 4<access>) accessDenied) then 14
    elif setEvent owner waiting.Handle <> accessDenied || resetEvent owner waiting.Handle <> accessDenied then 15
    elif pollEvent owner waiting.Handle <> timeout then 16
    else
        let modifying = openEvent limited name modify
        if modifying.Status <> success then 17
        elif setEvent limited modifying.Handle <> success || setEvent limited modifying.Handle <> success then 18
        elif pollEvent limited modifying.Handle <> accessDenied then 19
        elif pollEvent owner waiting.Handle <> success || pollEvent owner waiting.Handle <> timeout then 20
        elif setEvent limited modifying.Handle <> success || resetEvent limited modifying.Handle <> success then 21
        elif pollEvent owner waiting.Handle <> timeout then 22
        elif not (failedWith (openEvent owner name 0<access>) accessDenied) then 23
        elif not (failedWith (createEvent owner name 0<access> false true true) accessDenied) then 24
        elif not (failedWith (openEvent owner [| 66uy; 0uy |] 0<access>) nameNotFound) then 25
        else
            let fresh = newSession true (newDirectory 1) 1 eventRights
            let noAccess = createEvent fresh name 0<access> false false false
            if noAccess.Status <> success then 100
            elif pollEvent fresh noAccess.Handle <> accessDenied || setEvent fresh noAccess.Handle <> accessDenied then 101
            elif closeHandle fresh noAccess.Handle <> success then 102
            else 0

let private limitsAndRundown () : int =
    let directory = newDirectory 2
    let owner = newSession true directory 1 eventRights
    let peer = newSession true directory 2 eventRights
    let a = [| 65uy; 0uy |]
    let b = [| 66uy; 0uy |]
    let c = [| 67uy; 0uy |]
    let owned = createEvent owner a eventRights true false false
    if owned.Status <> success then 26
    elif pollEvent peer owned.Handle <> invalidHandle then 27
    elif not (failedWith (createEvent owner b eventRights true true false) noResources) then 28
    elif not (failedWith (createEvent owner a eventRights false true true) noResources) then 29
    elif not (failedWith (openEvent owner a eventRights) noResources) then 30
    elif not (failedWith (openEvent peer b eventRights) nameNotFound) then 31
    else
        let shared = openEvent peer a eventRights
        let other = newSession true directory 2 eventRights
        let separate = createEvent other b eventRights false true false
        if shared.Status <> success || separate.Status <> success then 32
        elif not (failedWith (createEvent other c eventRights true false false) noResources) then 33
        elif closeHandle owner owned.Handle <> success then 34
        elif pollEvent peer shared.Handle <> timeout then 35
        else
            let reused = openEvent owner b eventRights
            if reused.Status <> success then 36
            elif closeHandle owner owned.Handle <> invalidHandle || setEvent owner owned.Handle <> invalidHandle then 37
            elif pollEvent owner reused.Handle <> success then 38
            else
                rundown peer
                rundown peer
                if pollEvent peer shared.Handle <> invalidHandle || closeHandle peer shared.Handle <> invalidHandle then 39
                elif not (failedWith (openEvent owner a eventRights) nameNotFound) then 40
                elif not (failedWith (openEvent peer b eventRights) invalidHandle) then 41
                elif not (failedWith (createEvent peer c eventRights true false false) invalidHandle) then 42
                else
                    let reusedObject = createEvent other a eventRights true true false
                    if reusedObject.Status <> success then 43
                    elif resetEvent other reusedObject.Handle <> success || pollEvent other reusedObject.Handle <> timeout then 44
                    elif setEvent other reusedObject.Handle <> success then 45
                    elif pollEvent other reusedObject.Handle <> success || pollEvent other reusedObject.Handle <> success then 46
                    else
                        rundown owner
                        rundown other
                        let fresh = newSession true directory 2 eventRights
                        if not (failedWith (openEvent fresh a eventRights) nameNotFound) then 47
                        elif not (failedWith (openEvent fresh b eventRights) nameNotFound) then 48
                        else 0

let private zeroCapacity () : int =
    let name = [| 65uy; 0uy |]
    let noObjects = newSession true (newDirectory 0) 1 eventRights
    let noHandles = newSession true (newDirectory 1) 0 eventRights
    if not (failedWith (createEvent noObjects name eventRights false false false) noResources) then 49
    elif not (failedWith (createEvent noHandles name eventRights false false false) noResources) then 50
    elif closeHandle noHandles 1<handle> <> invalidHandle then 51
    elif pollEvent noObjects 0<handle> <> invalidHandle || pollEvent noObjects -1<handle> <> invalidHandle then 52
    else 0

let private duplicationAndWait () : int =
    let name = [| 65uy; 0uy |]
    let directory = newDirectory 1
    let owner = newSession true directory 1 eventRights
    let client = newSession false directory 1 synchronize
    let otherDirectory = newDirectory 1
    let otherOwner = newSession true otherDirectory 1 eventRights
    let isolated = newSession false otherDirectory 1 synchronize
    let original = createEvent owner name eventRights false true false
    let other = createEvent otherOwner name eventRights false true false
    if original.Status <> success || other.Status <> success then 53
    elif not (failedWith (duplicateHandle owner isolated original.Handle synchronize) accessDenied) then 54
    elif not (failedWith (duplicateHandle owner client original.Handle eventRights) accessDenied) then 55
    else
        let waiting = duplicateHandle owner client original.Handle synchronize
        if waiting.Status <> success then 56
        elif not (failedWith (duplicateHandle client owner waiting.Handle modify) accessDenied) then 57
        elif not (failedWith (duplicateHandle owner client original.Handle synchronize) noResources) then 58
        elif validWait client waiting.Handle <> success || validWait client waiting.Handle <> success then 59
        elif pollEvent client waiting.Handle <> success then 60
        elif validWait client waiting.Handle <> success || pollEvent owner original.Handle <> timeout then 61
        elif setEvent client waiting.Handle <> accessDenied then 62
        elif closeHandle client waiting.Handle <> success then 63
        else
            let reopened = duplicateHandle owner client original.Handle 0<access>
            if reopened.Status <> success then 64
            elif validWait client reopened.Handle <> accessDenied then 65
            elif validWait client waiting.Handle <> invalidHandle then 66
            elif not (failedWith (duplicateHandle client isolated waiting.Handle synchronize) invalidHandle) then 67
            else
                rundown client
                if not (failedWith (duplicateHandle owner client original.Handle synchronize) invalidHandle) then 68
                else 0

let private spawnFailedWith (result: SpawnResult) (expected: int<status>) : bool =
    match result with
    | SpawnFailed code -> code = expected
    | Spawned (child, _) ->
        rundown child
        false

let private inheritance () : int =
    let directory = newDirectory 3
    let parent = newSession true directory 3 eventRights
    let a = [| 65uy; 0uy |]
    let b = [| 66uy; 0uy |]
    let c = [| 67uy; 0uy |]
    let first = createEvent parent a eventRights false false false
    let second = createEvent parent b modify false false false
    let hidden = createEvent parent c eventRights false false false
    let waitA = { SourceHandle = first.Handle; Rights = synchronize }
    let modifyB = { SourceHandle = second.Handle; Rights = modify }
    let broadB = { SourceHandle = second.Handle; Rights = eventRights }
    if first.Status <> success || second.Status <> success || hidden.Status <> success then 69
    elif not (spawnFailedWith (spawnChild parent 2 1 [| waitA; modifyB |]) noResources) then 70
    elif not (spawnFailedWith (spawnChild parent 1 2 [| waitA; modifyB |]) noResources) then 71
    elif not (spawnFailedWith (spawnChild parent 2 2 [| waitA; broadB |]) accessDenied) then 72
    else
        match spawnChild parent 2 3 [| waitA; modifyB |] with
        | SpawnFailed _ -> 73
        | Spawned (child, handles) ->
            let waiting = handles.[0]
            let modifying = handles.[1]
            if not (failedWith (openEvent child c synchronize) nameNotFound) then 74
            elif not (failedWith (createEvent child c eventRights true true false) accessDenied) then 75
            elif not (failedWith (openEvent child a modify) accessDenied) then 76
            elif not (failedWith (createEvent child b eventRights true true true) accessDenied) then 77
            elif not (failedWith (duplicateHandle parent child first.Handle synchronize) accessDenied) then 78
            elif validWait child modifying <> accessDenied || setEvent child waiting <> accessDenied then 79
            elif setEvent parent first.Handle <> success || pollEvent child waiting <> success then 80
            elif pollEvent parent first.Handle <> timeout then 81
            else
                let named = openEvent child a synchronize
                if named.Status <> success then 82
                elif setEvent parent first.Handle <> success || pollEvent child named.Handle <> success then 83
                elif closeHandle parent first.Handle <> success then 84
                elif not (spawnFailedWith (spawnChild parent 2 2 [| modifyB; waitA |]) invalidHandle) then 85
                else
                    let replacement = createEvent parent a eventRights true true false
                    if replacement.Status <> success || pollEvent child waiting <> timeout then 86
                    elif closeHandle child named.Handle <> success || closeHandle child waiting <> success then 87
                    elif not (failedWith (openEvent child a synchronize) nameNotFound) then 88
                    else
                        rundown child
                        if setEvent child modifying <> invalidHandle || setEvent parent second.Handle <> success then 89
                        elif pollEvent parent replacement.Handle <> success then 90
                        else
                            rundown parent
                            if not (spawnFailedWith (spawnChild parent 0 0 [||]) invalidHandle) then 91
                            else 0

let private sharedLifetime () : int =
    let directory = newDirectory 1
    let parent = newSession true directory 1 eventRights
    let name = [| 65uy; 0uy |]
    let original = createEvent parent name eventRights false false false
    let waiting = { SourceHandle = original.Handle; Rights = synchronize }
    let modifying = { SourceHandle = original.Handle; Rights = modify }
    if original.Status <> success then 92
    else
        match spawnChild parent 1 3 [| waiting; modifying |] with
        | SpawnFailed _ -> 93
        | Spawned (child, handles) ->
            let both = openEvent child name eventRights
            if both.Status <> success then 94
            elif setEvent child handles.[1] <> success || pollEvent parent original.Handle <> success then 95
            elif pollEvent child handles.[0] <> timeout then 96
            else
                rundown parent
                let observer = newSession false directory 1 eventRights
                if not (failedWith (openEvent observer name eventRights) nameNotFound) then 97
                elif setEvent child both.Handle <> success || pollEvent child handles.[0] <> success then 98
                else
                    rundown child
                    if validWait child both.Handle <> invalidHandle then 99 else 0

let check () : int =
    let nameResult = names ()
    if nameResult <> 0 then nameResult
    else
        let accessResult = accessAndSignal ()
        if accessResult <> 0 then accessResult
        else
            let limitResult = limitsAndRundown ()
            if limitResult <> 0 then limitResult
            else
                let zeroResult = zeroCapacity ()
                if zeroResult <> 0 then zeroResult
                else
                    let duplicateResult = duplicationAndWait ()
                    if duplicateResult <> 0 then duplicateResult
                    else
                        let inheritanceResult = inheritance ()
                        if inheritanceResult <> 0 then inheritanceResult else sharedLifetime ()
