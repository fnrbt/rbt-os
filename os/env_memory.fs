module EnvMemory

// Memory grants for one launched user process (syscall 0x63).
//
// The launcher has already reserved the process's whole owner domain against the
// launch root, so nothing here reserves from the root: every page is charged to
// that domain or to a scope carved from it. One owner thread drives a Space, and
// only while the process is stopped at a syscall boundary. Guests name scopes and
// grants by IDs that are never reused, and mappings by page index in one window.

#if !HOST_TEST
open Units
open Addr
open Page
#endif
open UserProcess

let private windowBase : int64 = userWindowBase + 0x08000000L
let private windowPages = 4096L

// Bounds on owner-side records. Live records only: retired ones are removed.
let private maxScopes = 64
let private maxDepth = 8
let private maxGrants = 1024
let private maxMappings = 1024

let private failed = -1L

[<NoEquality; NoComparison>]
type private Scope =
    { ScopeId: int64
      ScopeParent: int64 // 0 is the process's owner domain
      ScopeDepth: int
      ScopeDomain: Domain
      mutable Doomed: bool }

[<NoEquality; NoComparison>]
type private Grant =
    { GrantId: int64
      GrantScope: int64
      GrantRegion: SharedRegion
      mutable Dropped: bool
      mutable Pins: int }

// The process clears MapRegion.Shared when the alias is unmapped or reaped.
[<NoEquality; NoComparison>]
type private Mapping =
    { MapStart: int64
      MapGrant: Grant
      MapRegion: Region }

[<NoEquality; NoComparison>]
type Space =
    private
        { Root: Launch.Root
          Proc: UserProc
          ProcGeneration: int64
          OwnerDomain: Domain
          mutable Open: bool
          mutable NextId: int64
          Scopes: ResizeArray<Scope> // creation order: parents precede children
          Grants: ResizeArray<Grant>
          Mappings: ResizeArray<Mapping> }

// Domains are cyclic, so compare identity through the mark, never structurally.
let private sameDomain (a: Domain) (b: Domain) : bool =
    let saved = a.Mark
    a.Mark <- saved + 1
    let same = b.Mark = a.Mark
    a.Mark <- saved
    same

let private chainActive (domain: Domain) : bool =
    let mutable current = Some domain
    let mutable active = true
    let mutable walking = true
    while walking do
        match current with
        | None -> walking <- false
        | Some node ->
            if node.Active then current <- node.Parent
            else
                active <- false
                walking <- false
    active

let private live (space: Space) : bool =
    space.Open
    && Launch.active space.Root
    && space.Proc.Alive
    && space.Proc.Generation = space.ProcGeneration
    && sameDomain space.Proc.Owner space.OwnerDomain
    && chainActive space.OwnerDomain
    && space.OwnerDomain.MemBudgetPages <= (Launch.budget space.Root).Pages

let private freshId (space: Space) : int64 =
    let id = space.NextId
    space.NextId <- id + 1L
    id

let private findScope (space: Space) (id: int64) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < space.Scopes.Count do
        if space.Scopes.[i].ScopeId = id then found <- i
        i <- i + 1
    found

let private findGrant (space: Space) (id: int64) : int =
    let mutable found = -1
    let mutable i = 0
    while found < 0 && i < space.Grants.Count do
        if space.Grants.[i].GrantId = id then found <- i
        i <- i + 1
    found

let private domainOf (space: Space) (id: int64) : Domain option =
    if id = 0L then Some space.OwnerDomain
    else
        let index = findScope space id
        if index < 0 then None else Some space.Scopes.[index].ScopeDomain

let private freePages (domain: Domain) : int64 =
    int64 domain.MemBudgetPages - int64 domain.UsedPages

let private forgetGrant (space: Space) (id: int64) : unit =
    let index = findGrant space id
    if index >= 0 then space.Grants.RemoveAt index

// Removes exactly this alias. If it is already gone, only the record is dropped.
let private unmapIndex (space: Space) (index: int) : bool =
    let mapping = space.Mappings.[index]
    let cleared =
        if mapping.MapRegion.Shared.IsNone then true
        else
            match unmapSharedRegion space.Proc mapping.MapRegion.UserVa with
            | Ok () -> true
            | Error _ -> false
    if cleared then
        space.Mappings.RemoveAt index
        mapping.MapGrant.Pins <- mapping.MapGrant.Pins - 1
    cleared

let private unmapGrant (space: Space) (grant: Grant) : bool =
    let mutable ok = true
    let mutable i = space.Mappings.Count - 1
    while i >= 0 do
        if space.Mappings.[i].MapGrant.GrantId = grant.GrantId then
            if not (unmapIndex space i) then ok <- false
        i <- i - 1
    ok

let private available (space: Space) (scope: int64) : int64 =
    match domainOf space scope with
    | Some domain when chainActive domain -> freePages domain
    | _ -> failed

let private deriveScope (space: Space) (parent: int64) (pages: int64) : int64 =
    match domainOf space parent with
    | None -> failed
    | Some domain ->
        let depth = if parent = 0L then 1 else space.Scopes.[findScope space parent].ScopeDepth + 1
        if space.Scopes.Count >= maxScopes || depth > maxDepth
           || pages <= 0L || pages > freePages domain then failed
        else
            let rights : DomainRights = { CanDerive = true; CanSpawn = false; CanHandover = false }
            match deriveWithThreads domain (int pages) 0 0 rights with
            | Error _ -> failed
            | Ok child ->
                let id = freshId space
                let scope : Scope =
                    { ScopeId = id; ScopeParent = parent; ScopeDepth = depth
                      ScopeDomain = child; Doomed = false }
                space.Scopes.Add scope
                id

let private allocate (space: Space) (scope: int64) (pages: int64) : int64 =
    match domainOf space scope with
    | None -> failed
    | Some domain ->
        if space.Grants.Count >= maxGrants || pages <= 0L || pages > freePages domain then failed
        else
            match createSharedRegion domain (int pages) with
            | Error _ -> failed
            | Ok region ->
                let id = freshId space
                let grant : Grant =
                    { GrantId = id; GrantScope = scope; GrantRegion = region
                      Dropped = false; Pins = 0 }
                space.Grants.Add grant
                id

// Every operand is bounded as int64 before it is negated, added or narrowed.
let private mapGrant (space: Space) (id: int64) (start: int64) (offset: int64) (count: int64) : int64 =
    let index = findGrant space id
    if index < 0 || space.Mappings.Count >= maxMappings
       || count = 0L || count < -windowPages || count > windowPages
       || start < 0L || start >= windowPages || offset < 0L then failed
    else
        let grant = space.Grants.[index]
        let pages = if count < 0L then -count else count
        if grant.Dropped || pages > windowPages - start
           || offset > int64 grant.GrantRegion.Pages - pages then failed
        else
            let va = windowBase + start * 4096L
            let perm = if count > 0L then UserProcess.ReadWrite else UserProcess.ReadOnly
            // Rejects any overlap with the process's existing regions.
            match mapSharedRegion space.Proc grant.GrantRegion va (int offset) (int pages) perm with
            | Error _ -> failed
            | Ok region ->
                let mapping : Mapping =
                    { MapStart = start; MapGrant = grant; MapRegion = space.Proc.Regions.[region] }
                grant.Pins <- grant.Pins + 1
                space.Mappings.Add mapping
                va

let private unmapAt (space: Space) (start: int64) : int64 =
    let mutable index = -1
    let mutable i = 0
    while index < 0 && i < space.Mappings.Count do
        if space.Mappings.[i].MapStart = start then index <- i
        i <- i + 1
    if index < 0 then failed
    else
        let grant = space.Mappings.[index].MapGrant
        if not (unmapIndex space index) then failed
        else
            if grant.Dropped && grant.Pins = 0 then forgetGrant space grant.GrantId
            0L

// Existing aliases keep the pages alive and charged until the last one goes.
let private dropGrant (space: Space) (id: int64) : int64 =
    let index = findGrant space id
    if index < 0 || space.Grants.[index].Dropped then failed
    else
        let grant = space.Grants.[index]
        grant.Dropped <- true
        releaseSharedRegion grant.GrantRegion
        if grant.Pins = 0 then forgetGrant space id
        0L

let private withdrawGrant (space: Space) (id: int64) : int64 =
    let index = findGrant space id
    if index < 0 then failed
    else
        let grant = space.Grants.[index]
        if not (unmapGrant space grant) then failed
        else
            releaseSharedRegion grant.GrantRegion
            forgetGrant space id
            0L

let private isDoomed (space: Space) (id: int64) : bool =
    let index = findScope space id
    index >= 0 && space.Scopes.[index].Doomed

let private revokeScope (space: Space) (id: int64) : int64 =
    let target = findScope space id
    if target < 0 then failed
    else
        // Parents precede children, so one forward pass marks the whole subtree.
        for i = target to space.Scopes.Count - 1 do
            let scope = space.Scopes.[i]
            scope.Doomed <- i = target || isDoomed space scope.ScopeParent
        // Aliases go first: no page may be freed while the guest can reach it.
        let mutable ok = true
        for i = 0 to space.Grants.Count - 1 do
            let grant = space.Grants.[i]
            if isDoomed space grant.GrantScope then
                if not (unmapGrant space grant) then ok <- false
        if not ok then
            // Keep every record, so the caller can retry and close can finish.
            for i = 0 to space.Scopes.Count - 1 do space.Scopes.[i].Doomed <- false
            failed
        else
            let mutable g = space.Grants.Count - 1
            while g >= 0 do
                let grant = space.Grants.[g]
                if isDoomed space grant.GrantScope then
                    releaseSharedRegion grant.GrantRegion
                    space.Grants.RemoveAt g
                g <- g - 1
            revokeDomain space.Scopes.[target].ScopeDomain
            let mutable s = space.Scopes.Count - 1
            while s >= 0 do
                if space.Scopes.[s].Doomed then space.Scopes.RemoveAt s
                s <- s - 1
            0L

/// Bind a process to its launch root. The launcher must already have reserved all of
/// `sb.Owner` from `root`. An ineligible pair yields a closed Space: every call fails.
let attach (root: Launch.Root) (sb: UserProc) : Space =
    let space : Space =
        { Root = root
          Proc = sb
          ProcGeneration = sb.Generation
          OwnerDomain = sb.Owner
          Open = true
          NextId = 1L
          Scopes = ResizeArray<Scope>()
          Grants = ResizeArray<Grant>()
          Mappings = ResizeArray<Mapping>() }
    if not (live space) then space.Open <- false
    space

/// Serve one syscall. Any failure is -1 and leaves the guest's grants usable.
///   0 scope                      -> free pages
///   1 parent scope, pages        -> new scope
///   2 scope, pages               -> new zeroed grant
///   3 grant, page, offset, count -> address (count > 0 read-write, < 0 read-only)
///   4 page                       -> unmap the mapping that starts there
///   5 grant                      -> drop the handle; mappings stay
///   6 grant                      -> withdraw the grant and all its mappings
///   7 scope                      -> revoke the scope and everything below it
let call (space: Space) (op: int64) (arg: int64) (arg2: int64) (arg3: int64) (arg4: int64) : int64 =
    if not (live space) then failed
    elif op = 0L then available space arg
    elif op = 1L then deriveScope space arg arg2
    elif op = 2L then allocate space arg arg2
    elif op = 3L then mapGrant space arg arg2 arg3 arg4
    elif op = 4L then unmapAt space arg
    elif op = 5L then dropGrant space arg
    elif op = 6L then withdrawGrant space arg
    elif op = 7L then revokeScope space arg
    else failed

/// Release everything issued here. Idempotent, and valid after the launch root is
/// revoked. Call it before killing the process; it does neither that nor revokes
/// the process's owner domain.
let close (space: Space) : unit =
    if space.Open then
        space.Open <- false
        let mutable i = space.Mappings.Count - 1
        while i >= 0 do
            unmapIndex space i |> ignore
            i <- i - 1
        // A surviving alias would still hold its own reference to the pages.
        for g = 0 to space.Grants.Count - 1 do
            releaseSharedRegion space.Grants.[g].GrantRegion
        for s = 0 to space.Scopes.Count - 1 do
            revokeDomain space.Scopes.[s].ScopeDomain
        space.Mappings.Clear()
        space.Grants.Clear()
        space.Scopes.Clear()

#if !HOST_TEST
let private bootstrapGpa = 0xC0000000L

let private pageIsZero (page: KPtr) : bool =
    let mutable zero = true
    let mutable i = 0
    while zero && i < 512 do
        if kRd64 page (i * 8<bytes>) <> 0L then zero <- false
        i <- i + 1
    zero

// One allocation: inside assigned RAM, below the bootstrap link, zeroed, writable.
let private checkPage (ramBytes: int64) : bool =
    let page = UmSection.umTryNewPage ()
    if page = kptrNull then false
    else
        let physical = int64 (paddrOfKva page)
        let limit = min ramBytes bootstrapGpa
        let mutable ok = physical > 0L && physical <= limit - 4096L && pageIsZero page
        if ok then
            for i = 0 to 511 do kWr64 page (i * 8<bytes>) 0x5AA55AA55AA55AA5L
            if kRd64 page 0<bytes> <> 0x5AA55AA55AA55AA5L
               || kRd64 page 4088<bytes> <> 0x5AA55AA55AA55AA5L then ok <- false
        let freed = pageTryFreeK page
        ok && freed

/// Native guest self-check: a page is local and zeroed, and so is one allocated after
/// a dirtied page was freed. The second need not be the same frame.
let nativeCheck () : bool =
    let ramBytes = RtBoot.rtBootRd 0xD8L
    ramBytes >= 4096L && checkPage ramBytes && checkPage ramBytes
#endif
