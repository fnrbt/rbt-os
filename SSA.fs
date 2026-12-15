/// SSA construction: Cytron phi placement + dominator-tree rename
module Fsc.SSA

open Fsc.Types
open Fsc.CfgIR
open Fsc.Dominators
module S = Fsc.STX

// ============================================================================
// Types
// ============================================================================

type Phi = {
    Var: string
    Result: string
    mutable Args: Map<BlockId, Atom>
}

type SSABlock = {
    Id: BlockId
    Phis: Phi list
    Stmts: S.Stmt list
    Term: CfgTerm
    Preds: BlockId list
    Succs: BlockId list
}

// ============================================================================
// Collect variable definitions per block
// ============================================================================

let private collectDefs (blocks: Map<BlockId, CfgBlock>) : Map<string, Set<BlockId>> =
    let mutable defs : Map<string, Set<BlockId>> = Map.empty

    let addDef (v: string) (blockId: BlockId) =
        let existing = Map.tryFind v defs |> Option.defaultValue Set.empty
        defs <- Map.add v (Set.add blockId existing) defs

    for kvp in blocks do
        for stmt in kvp.Value.Stmts do
            match stmt with
            | S.SLet(name, _, _) | S.SSet(name, _) -> addDef name kvp.Key
            | _ -> ()

    defs

// ============================================================================
// Phase 1: Phi placement (Cytron algorithm)
// ============================================================================

type private PhiPlacement = Map<BlockId, Set<string>>

let private placePhis (defs: Map<string, Set<BlockId>>) (domInfo: DomInfo) : PhiPlacement =
    let mutable result : PhiPlacement = Map.empty

    for kvp in defs do
        let v = kvp.Key
        let defBlocks = kvp.Value

        if Set.count defBlocks > 1 then
            let mutable worklist = Set.toList defBlocks
            let mutable hasPhiAt = Set.empty

            while not (List.isEmpty worklist) do
                let d = worklist.Head
                worklist <- worklist.Tail
                let frontier = Map.tryFind d domInfo.DomFrontier |> Option.defaultValue Set.empty
                for y in frontier do
                    if not (Set.contains y hasPhiAt) then
                        hasPhiAt <- Set.add y hasPhiAt
                        let existing = Map.tryFind y result |> Option.defaultValue Set.empty
                        result <- Map.add y (Set.add v existing) result
                        if not (Set.contains y defBlocks) then
                            worklist <- y :: worklist

    result

// ============================================================================
// Phase 2: Rename (single dom-tree walk)
// ============================================================================

/// Rename variables in an STX.Expr using current name stacks
let rec private renameExpr (stacks: Map<string, string list>) (e: S.Expr) : S.Expr =
    match e with
    | S.EVar(v, ty) ->
        match Map.tryFind v stacks with
        | Some (top :: _) -> S.EVar(top, ty)
        | _ -> e
    | S.EOp(op, args) -> S.EOp(op, args |> List.map (renameExpr stacks))
    | S.EAlloc(tn, tag, fields) -> S.EAlloc(tn, tag, fields |> List.map (renameExpr stacks))
    | S.EField(e, i) -> S.EField(renameExpr stacks e, i)
    | S.ETag e -> S.ETag(renameExpr stacks e)
    | S.ETagTest(e, t) -> S.ETagTest(renameExpr stacks e, t)
    | S.EArrayGet(a, i) -> S.EArrayGet(renameExpr stacks a, renameExpr stacks i)
    | S.EMakeClosure(name, env) -> S.EMakeClosure(name, env |> List.map (renameExpr stacks))
    | S.ELoadBox e -> S.ELoadBox(renameExpr stacks e)
    | S.ECall(target, name, tas, rt, args) ->
        S.ECall(target |> Option.map (renameExpr stacks), name, tas, rt, args |> List.map (renameExpr stacks))
    | S.EClosureCall(c, args) ->
        S.EClosureCall(renameExpr stacks c, args |> List.map (renameExpr stacks))
    | S.EBuiltin(name, args) -> S.EBuiltin(name, args |> List.map (renameExpr stacks))
    | S.ENewArray(ty, elems) -> S.ENewArray(ty, elems |> List.map (renameExpr stacks))
    | S.ENewObj(ty, args) -> S.ENewObj(ty, args |> List.map (renameExpr stacks))
    | S.ETypeTest(e, ty) -> S.ETypeTest(renameExpr stacks e, ty)
    | S.EUpcast(e, ty) -> S.EUpcast(renameExpr stacks e, ty)
    | S.EDowncast(e, ty) -> S.EDowncast(renameExpr stacks e, ty)
    | S.EILFieldGet(e, tn, fn) -> S.EILFieldGet(e |> Option.map (renameExpr stacks), tn, fn)
    | S.EAllocBox e -> S.EAllocBox(renameExpr stacks e)
    | S.EAddressOf e -> S.EAddressOf(renameExpr stacks e)
    | S.ELit _ | S.ENull _ | S.EEnvGet _ | S.EDefaultValue _ -> e

let private renameAtom (stacks: Map<string, string list>) (a: Atom) : Atom =
    match a with
    | AVar v ->
        match Map.tryFind v stacks with
        | Some (top :: _) -> AVar top
        | _ -> a
    | ALit _ -> a

let private renameTerm (stacks: Map<string, string list>) (t: CfgTerm) : CfgTerm =
    match t with
    | TGoto target -> TGoto target
    | TIf(cond, t1, t2) -> TIf(renameExpr stacks cond, t1, t2)
    | TReturn atoms -> TReturn(atoms |> List.map (renameAtom stacks))
    | THalt atom -> THalt(renameAtom stacks atom)
    | TThrowExn atom -> TThrowExn(renameAtom stacks atom)

// ============================================================================
// SSA construction
// ============================================================================

let constructSSA (cfg: CfgGraph) (domInfo: DomInfo) : Map<BlockId, SSABlock> =
    let defs = collectDefs cfg.Blocks
    let phiPlacement = placePhis defs domInfo

    let mutable counter = 0
    // SSA names use their own separator ('), which no later name generator
    // produces: CpsEmit/Linearize temporaries are "$<prefix>_<n>" with their
    // own counters, so "$op_19" for a user `op` used to collide with the
    // comparison temp "$op_19" (V's NVMe WRITE-became-READ bug).
    let freshName (v: string) =
        counter <- counter + 1
        sprintf "$%s'%d" v counter

    let mutable stacks : Map<string, string list> = Map.empty

    let pushName (v: string) (ssaName: string) =
        let stack = Map.tryFind v stacks |> Option.defaultValue []
        stacks <- Map.add v (ssaName :: stack) stacks

    let mutable ssaBlocks : Map<BlockId, SSABlock> = Map.empty

    // Create phi nodes for all blocks (with empty args initially)
    let mutable phiNodes : Map<BlockId, Phi list> =
        phiPlacement |> Map.map (fun _ vars ->
            vars |> Set.toList |> List.map (fun v ->
                let result = freshName (sprintf "%s_phi" v)
                { Var = v; Result = result; Args = Map.empty }))

    let rec walkDomTree (blockId: BlockId) =
        let savedStacks = stacks

        match Map.tryFind blockId cfg.Blocks with
        | None -> ()
        | Some block ->

        // 1. Process phis: push their result names onto stacks
        let phis = Map.tryFind blockId phiNodes |> Option.defaultValue []
        for phi in phis do
            pushName phi.Var phi.Result

        // 2. Rename statements
        let renamedStmts = block.Stmts |> List.map (fun stmt ->
            match stmt with
            | S.SLet(name, ty, e) ->
                let e' = renameExpr stacks e
                let ssaName = freshName name
                pushName name ssaName
                S.SLet(ssaName, ty, e')
            | S.SSet(name, e) ->
                // SSet becomes SLet in SSA
                let e' = renameExpr stacks e
                let ssaName = freshName name
                pushName name ssaName
                S.SLet(ssaName, TUnknown, e')
            | S.SDo e -> S.SDo(renameExpr stacks e)
            | S.SFieldSet(e, i, v) -> S.SFieldSet(renameExpr stacks e, i, renameExpr stacks v)
            | S.SArraySet(a, i, v) ->
                S.SArraySet(renameExpr stacks a, renameExpr stacks i, renameExpr stacks v)
            | S.SStoreBox(e, v) -> S.SStoreBox(renameExpr stacks e, renameExpr stacks v)
            | S.SILFieldSet(e, tn, fn, v) ->
                S.SILFieldSet(e |> Option.map (renameExpr stacks), tn, fn, renameExpr stacks v)
            | S.SAddressSet(e, v) -> S.SAddressSet(renameExpr stacks e, renameExpr stacks v))

        // 3. Rename terminator
        let renamedTerm = renameTerm stacks block.Term

        // 4. Fill phi args for successors
        for succ in block.Succs do
            match Map.tryFind succ phiNodes with
            | None -> ()
            | Some succPhis ->
                for phi in succPhis do
                    let atom =
                        match Map.tryFind phi.Var stacks with
                        | Some (top :: _) -> AVar top
                        | _ -> ALit (LIR.LInt 0L)  // variable not defined on this edge
                    phi.Args <- Map.add blockId atom phi.Args

        // 5. Save SSA block
        ssaBlocks <- Map.add blockId {
            Id = blockId
            Phis = phis
            Stmts = renamedStmts
            Term = renamedTerm
            Preds = block.Preds
            Succs = block.Succs
        } ssaBlocks

        // 6. Recurse to dom-tree children
        let children = Map.tryFind blockId domInfo.DomChildren |> Option.defaultValue []
        for child in children do
            walkDomTree child

        // 7. Restore stacks
        stacks <- savedStacks

    walkDomTree cfg.Entry
    ssaBlocks
