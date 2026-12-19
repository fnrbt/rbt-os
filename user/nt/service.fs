module NtService

open NtStatus
open NtObjects

// The receiving endpoint selects the session. Neither the directory nor a
// caller identifier is in the record. Dispatch is serialized by its owner.
let private result (code: int<status>) =
    { Status = code; Handle = 0<handle> }

let dispatch session (record: byte[]) start length =
    let request = NtRecord.decode record start length
    if request.Status <> success then result request.Status
    elif request.Op = 1 then
        createEvent session request.Name request.Rights
            ((request.Flags &&& 1) <> 0) ((request.Flags &&& 2) <> 0) ((request.Flags &&& 4) <> 0)
    elif request.Op = 2 then openEvent session request.Name request.Rights
    elif request.Op = 3 then result (setEvent session request.Handle)
    elif request.Op = 4 then result (resetEvent session request.Handle)
    elif request.Op = 5 then result (pollEvent session request.Handle)
    elif request.Op = 6 then result (closeHandle session request.Handle)
    else result invalidParameter
