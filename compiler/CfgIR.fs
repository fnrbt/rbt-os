/// CFG types + STX.Term → CfgGraph builder
module Fsc.CfgIR

open Fsc.Types
module S = Fsc.STX

// ============================================================================
// Types
// ============================================================================

type BlockId = int

type Atom =
    | AVar of string
    | ALit of LIR.Literal

type CfgTerm =
    | TGoto of BlockId
    | TIf of S.Expr * BlockId * BlockId
    | TReturn of Atom list
    | THalt of Atom
    | TThrowExn of Atom

type CfgBlock = {
    Id: BlockId
    Stmts: S.Stmt list
    Term: CfgTerm
    mutable Preds: BlockId list
    Succs: BlockId list
}

type CfgGraph = {
    Entry: BlockId
    Blocks: Map<BlockId, CfgBlock>
    FunDefs: S.FunDef list
}

/// Control frame for resolving Break/Continue depth
type private CtrlFrame =
    | BlockFrame of breakTarget:BlockId * resultVar:string
    | LoopFrame of loopHead:BlockId * breakTarget:BlockId * resultVar:string
    | TryFrame of catchEntryId:BlockId * catchVar:string

// ============================================================================
// STX Expr → Atom
// ============================================================================

let mutable private atomCounter = 0
let private freshAtomName () =
    atomCounter <- atomCounter + 1
    sprintf "$tmp_%d" atomCounter

/// Convert an STX.Expr to an Atom, optionally generating a SLet binding
let exprToAtom (e: S.Expr) : S.Stmt list * Atom =
    match e with
    | S.EVar(v, _) -> [], AVar v
    | S.ELit lit -> [], ALit lit
    | _ ->
        let tmp = freshAtomName()
        [S.SLet(tmp, TUnknown, e)], AVar tmp

let atomToExpr (a: Atom) : S.Expr =
    match a with
    | AVar v -> S.EVar(v, TUnknown)
    | ALit lit -> S.ELit lit

// ============================================================================
// Block accumulator
// ============================================================================

type private Builder() =
    let mutable nextId = 0
    let mutable blocks : CfgBlock list = []

    member _.FreshId() =
        let id = nextId
        nextId <- nextId + 1
        id

    member _.AddBlock(id: BlockId, stmts: S.Stmt list, term: CfgTerm) =
        let succs =
            match term with
            | TGoto target -> [target]
            | TIf(_, t, f) -> [t; f]
            | TReturn _ | THalt _ | TThrowExn _ -> []
        blocks <- { Id = id; Stmts = stmts; Term = term; Preds = []; Succs = succs } :: blocks

    member _.GetBlocks() = blocks

// ============================================================================
// CFG construction
// ============================================================================

/// Build a CFG from an STX.Term.
/// `build` takes accumulated stmts for the current block, the current block ID,
/// the control stack, and the term. It finishes blocks as needed.
let buildCFG (term: S.Term) : CfgGraph =
    let builder = Builder()
    let mutable funDefs : S.FunDef list = []

    /// Process a term. `blockId` is the current block being built, `stmts` are
    /// the statements accumulated so far for that block.
    /// This function adds finished blocks to the builder.
    let rec build (blockId: BlockId) (stmts: S.Stmt list) (ctrlStack: CtrlFrame list) (t: S.Term) : unit =
        match t with
        | S.TSeq(ss, t) ->
            build blockId (stmts @ ss) ctrlStack t

        | S.THalt e ->
            let extraStmts, atom = exprToAtom e
            builder.AddBlock(blockId, stmts @ extraStmts, THalt atom)

        | S.TReturn vs ->
            let allStmts, atoms =
                vs |> List.fold (fun (ss, atoms) v ->
                    let s, a = exprToAtom v
                    ss @ s, atoms @ [a]) ([], [])
            builder.AddBlock(blockId, stmts @ allStmts, TReturn atoms)

        | S.TThrow e ->
            // Check if inside a try frame — if so, redirect to catch block
            let tryFrame = ctrlStack |> List.tryFind (function TryFrame _ -> true | _ -> false)
            match tryFrame with
            | Some(TryFrame(catchEntryId, catchVar)) ->
                let s, a = exprToAtom e
                let assignStmt = S.SLet(catchVar, TUnknown, atomToExpr a)
                builder.AddBlock(blockId, stmts @ s @ [assignStmt], TGoto catchEntryId)
            | _ ->
                let s, a = exprToAtom e
                builder.AddBlock(blockId, stmts @ s, TThrowExn a)

        | S.TRethrow ->
            builder.AddBlock(blockId, stmts, TReturn [ALit LIR.LUnit])

        | S.TIf(cond, thenBranch, elseBranch) ->
            let thenId = builder.FreshId()
            let elseId = builder.FreshId()
            // Finish current block with conditional branch
            builder.AddBlock(blockId, stmts, TIf(cond, thenId, elseId))
            // Build branches — they each start fresh blocks
            build thenId [] ctrlStack thenBranch
            build elseId [] ctrlStack elseBranch

        | S.TBlock(body, after) ->
            let breakTargetId = builder.FreshId()
            let resultVar = sprintf "$block_%d" blockId
            let frame = BlockFrame(breakTargetId, resultVar)
            build blockId stmts (frame :: ctrlStack) body
            // Break target block: continue with "after" if present, else halt
            if not (builder.GetBlocks() |> List.exists (fun b -> b.Id = breakTargetId)) then
                match after with
                | Some afterTerm -> build breakTargetId [] ctrlStack afterTerm
                | None -> builder.AddBlock(breakTargetId, [], THalt(AVar resultVar))

        | S.TLoop(body, after) ->
            let loopHeadId = builder.FreshId()
            let breakTargetId = builder.FreshId()
            let resultVar = sprintf "$loop_%d" blockId
            // Finish current block: jump to loop head
            builder.AddBlock(blockId, stmts, TGoto loopHeadId)
            // Build loop body starting at loopHeadId
            let frame = LoopFrame(loopHeadId, breakTargetId, resultVar)
            build loopHeadId [] (frame :: ctrlStack) body
            // Emit break target: either the "after" continuation or halt
            if not (builder.GetBlocks() |> List.exists (fun b -> b.Id = breakTargetId)) then
                match after with
                | Some afterTerm -> build breakTargetId [] ctrlStack afterTerm
                | None -> builder.AddBlock(breakTargetId, [], THalt(AVar resultVar))

        | S.TBreak(depth, vs) ->
            // TryFrames are transparent to break/continue depth
            let nonTryFrames = ctrlStack |> List.filter (function TryFrame _ -> false | _ -> true)
            let frame = nonTryFrames |> List.item depth
            match frame with
            | BlockFrame(breakTarget, resultVar) | LoopFrame(_, breakTarget, resultVar) ->
                let extraStmts =
                    match vs with
                    | [v] -> [S.SLet(resultVar, TUnknown, v)]
                    | _ -> [S.SLet(resultVar, TUnit, S.ELit LIR.LUnit)]
                builder.AddBlock(blockId, stmts @ extraStmts, TGoto breakTarget)
            | TryFrame _ -> ()  // unreachable

        | S.TContinue depth ->
            // TryFrames are transparent to break/continue depth
            let nonTryFrames = ctrlStack |> List.filter (function TryFrame _ -> false | _ -> true)
            let frame = nonTryFrames |> List.item depth
            match frame with
            | LoopFrame(loopHead, _, _) ->
                builder.AddBlock(blockId, stmts, TGoto loopHead)
            | BlockFrame _ ->
                builder.AddBlock(blockId, stmts, TReturn [ALit LIR.LUnit])
            | TryFrame _ -> ()  // unreachable

        | S.TLetRec(defs, body) ->
            funDefs <- defs @ funDefs
            build blockId stmts ctrlStack body

        | S.TTry(body, Some(catchVar, _catchTy, catchBody), _finally) ->
            // Build try body with TryFrame on stack so TThrow redirects to catch block
            let catchEntryId = builder.FreshId()
            let frame = TryFrame(catchEntryId, catchVar)
            build blockId stmts (frame :: ctrlStack) body
            // Build catch body starting from catchEntryId
            build catchEntryId [] ctrlStack catchBody
        | S.TTry(body, None, _finally) ->
            build blockId stmts ctrlStack body

    let entryId = builder.FreshId()
    build entryId [] [] term

    // Build block map and compute predecessors
    let blockMap =
        builder.GetBlocks()
        |> List.map (fun b -> b.Id, b)
        |> Map.ofList

    for kvp in blockMap do
        for succ in kvp.Value.Succs do
            match Map.tryFind succ blockMap with
            | Some succBlock ->
                succBlock.Preds <- kvp.Key :: succBlock.Preds
            | None -> ()

    { Entry = entryId; Blocks = blockMap; FunDefs = funDefs }
