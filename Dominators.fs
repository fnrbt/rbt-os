/// Dominator analysis using Cooper-Harvey-Kennedy iterative algorithm
module Fsc.Dominators

open Fsc.CfgIR

// ============================================================================
// Types
// ============================================================================

type DomInfo = {
    IDom: Map<BlockId, BlockId>
    DomFrontier: Map<BlockId, Set<BlockId>>
    DomChildren: Map<BlockId, BlockId list>
    DomPreorder: BlockId list
}

// ============================================================================
// Reverse postorder via DFS
// ============================================================================

let private reversePostorder (cfg: CfgGraph) : BlockId list =
    let mutable visited = Set.empty
    let mutable order = []

    let rec dfs (blockId: BlockId) =
        if Set.contains blockId visited then ()
        else
            visited <- Set.add blockId visited
            match Map.tryFind blockId cfg.Blocks with
            | Some block ->
                for succ in block.Succs do
                    dfs succ
                order <- blockId :: order
            | None -> ()

    dfs cfg.Entry
    order

// ============================================================================
// Cooper-Harvey-Kennedy dominator computation
// ============================================================================

let computeDominators (cfg: CfgGraph) : DomInfo =
    let rpo = reversePostorder cfg
    let rpoIndex =
        rpo |> List.mapi (fun i b -> b, i) |> Map.ofList

    let entry = cfg.Entry

    // Initialize: idom[entry] = entry, others undefined
    let mutable idom : Map<BlockId, BlockId> = Map.ofList [entry, entry]

    let intersect (b1: BlockId) (b2: BlockId) : BlockId =
        let mutable finger1 = b1
        let mutable finger2 = b2
        while finger1 <> finger2 do
            while Map.find finger1 rpoIndex > Map.find finger2 rpoIndex do
                finger1 <- Map.find finger1 idom
            while Map.find finger2 rpoIndex > Map.find finger1 rpoIndex do
                finger2 <- Map.find finger2 idom
        finger1

    // Iterative fixed point
    let mutable changed = true
    while changed do
        changed <- false
        for b in rpo do
            if b <> entry then
                match Map.tryFind b cfg.Blocks with
                | Some block ->
                    // Find first processed predecessor
                    let processedPreds =
                        block.Preds |> List.filter (fun p -> Map.containsKey p idom)
                    match processedPreds with
                    | [] -> ()
                    | firstPred :: restPreds ->
                        let mutable newIdom = firstPred
                        for p in restPreds do
                            newIdom <- intersect p newIdom
                        match Map.tryFind b idom with
                        | Some oldIdom when oldIdom = newIdom -> ()
                        | _ ->
                            idom <- Map.add b newIdom idom
                            changed <- true
                | None -> ()

    // Compute dominance frontiers
    let mutable domFrontier : Map<BlockId, Set<BlockId>> =
        rpo |> List.map (fun b -> b, Set.empty) |> Map.ofList

    for b in rpo do
        match Map.tryFind b cfg.Blocks with
        | Some block ->
            if block.Preds.Length >= 2 then
                for p in block.Preds do
                    let mutable runner = p
                    while runner <> Map.find b idom do
                        domFrontier <- Map.add runner (Set.add b (Map.find runner domFrontier)) domFrontier
                        runner <- Map.find runner idom
        | None -> ()

    // Compute dom-tree children
    let mutable domChildren : Map<BlockId, BlockId list> =
        rpo |> List.map (fun b -> b, []) |> Map.ofList

    for b in rpo do
        if b <> entry then
            let parent = Map.find b idom
            domChildren <- Map.add parent (b :: (Map.find parent domChildren)) domChildren

    // Reverse children lists so they're in RPO order
    domChildren <- domChildren |> Map.map (fun _ children -> List.rev children)

    // Compute dom-tree preorder
    let mutable preorder = []
    let rec walkTree (b: BlockId) =
        preorder <- b :: preorder
        for child in Map.find b domChildren do
            walkTree child
    walkTree entry
    preorder <- List.rev preorder

    {
        IDom = idom
        DomFrontier = domFrontier
        DomChildren = domChildren
        DomPreorder = preorder
    }
