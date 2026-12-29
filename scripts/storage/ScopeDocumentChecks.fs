module ScopeDocumentChecks

// VfsScope documents and save targets over the memory provider, as compiled by rbtc.
// main returns 42, or the number of the first failed check.
open VfsScope

let private failed = [| 0L |]
let private check (code: int64) (passed: bool) : unit =
    if failed.[0] = 0L && not passed then failed.[0] <- code

let private passes (code: int64) (result: ScopeResult<unit>) : unit =
    match result with | Ok _ -> () | Err _ -> check code false

let private holds (code: int64) (expected: byte[]) (result: ScopeResult<byte[]>) : unit =
    match result with
    | Err _ -> check code false
    | Ok found ->
        check code (found.Length = expected.Length)
        if found.Length = expected.Length then
            for i = 0 to expected.Length - 1 do check code (found.[i] = expected.[i])

let private checkDraft (grant: Grant) (doc: Document) (frozen: Document) (draft: Draft) : unit =
    let original = [| 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy |]
    let edited = [| 1uy; 2uy; 20uy; 21uy; 30uy; 0uy; 0uy; 0uy; 0uy; 40uy; 41uy; 0uy; 0uy |]
    passes 110L (writeDraft draft 2L [| 20uy; 21uy; 22uy; 23uy |])
    passes 111L (writeDraft draft 4L [| 30uy; 31uy; 32uy; 33uy |])
    holds 112L [| 1uy; 2uy; 20uy; 21uy; 30uy; 31uy; 32uy; 33uy |] (readDraft draft 0L 8)
    // Neither staged nor original bytes past the cut may come back.
    passes 113L (truncateDraft draft 5L)
    passes 114L (writeDraft draft 9L [| 40uy; 41uy |])
    passes 115L (truncateDraft draft 13L)
    match draftSize draft with | Ok size -> check 116L (size = 13L) | Err _ -> check 116L false
    holds 117L edited (readDraft draft 0L 13)
    holds 118L original (readRange grant "doc" 0L 8)
    // The commit follows the object, not a new file at its old path.
    passes 120L (rename grant "doc" "moved")
    passes 121L (write grant "doc" [| 99uy |])
    holds 122L original (readDocument frozen 0L 8)
    passes 123L (commitDraft draft)
    holds 124L edited (readRange grant "moved" 0L 13)
    holds 125L [| 99uy |] (readRange grant "doc" 0L 1)
    holds 126L edited (readDocument doc 0L 13)
    match readDocument frozen 0L 8 with | Err Changed -> () | _ -> check 127L false

/// Stage a replacement, optionally move the file away and back, then commit.
let private replace (grant: Grant) (data: byte[]) (moveBack: bool) : ScopeResult<unit> =
    match openSaveTarget grant 1L "slot" ReplaceExisting with
    | Err e -> Err e
    | Ok target ->
        match beginSave target with
        | Err e -> Err e
        | Ok draft ->
            passes 200L (writeDraft draft 0L data)
            if moveBack then
                passes 201L (rename grant "slot" "away")
                passes 202L (rename grant "away" "slot")
            commitDraft draft

let private checkSlot (grant: Grant) : unit =
    let original = [| 5uy; 6uy; 7uy |]
    passes 210L (write grant "slot" original)
    match openDocument grant 1L "slot" ReadOnly with
    | Err _ -> check 211L false
    | Ok witness ->
        match replace grant [| 9uy |] true with | Err Conflict -> () | _ -> check 212L false
        // The content revision survived both renames; only the slot changed.
        holds 213L original (readDocument witness 0L 3)
        holds 214L original (readRange grant "slot" 0L 3)
        // A new approval of the same slot does replace the whole file.
        passes 215L (replace grant [| 9uy |] false)
        holds 216L [| 9uy |] (readRange grant "slot" 0L 3)

let main () : int64 =
    match issueRootGrant (createMemProvider ()) 1L "" ReadWrite 0x7FFFFFFFFFFFFFFFL 100 with
    | Err _ -> check 100L false
    | Ok grant ->
        passes 101L (write grant "doc" [| 1uy; 2uy; 3uy; 4uy; 5uy; 6uy; 7uy; 8uy |])
        match openDocument grant 1L "doc" ReadWrite with
        | Err _ -> check 102L false
        | Ok doc ->
            match delegateDocument doc 2L ReadOnly, beginDraft doc with
            | Ok frozen, Ok draft -> checkDraft grant doc frozen draft
            | _ -> check 103L false
            checkSlot grant
            revoke grant
            match readDocument doc 0L 1 with | Err Revoked -> () | _ -> check 220L false
    if failed.[0] = 0L then 42L else failed.[0]
