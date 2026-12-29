/// The trusted side of rbtshell.dll: what one guest process may open.
///
/// A provider belongs to one process, and holding it is the process's whole authority. Trusted
/// code binds an exact target to an activation it has already chosen, so a request only selects a
/// grant: its text never reaches a launcher. Calls on one provider must be serialized.
module ShellActivation

/// What a grant opens. The callback returns whether that really happened, and must not throw.
type Activation =
    | LaunchApp of (unit -> bool)     // rbt-app:<id>
    | OpenDocument of (unit -> bool)  // C:\Documents\<name>.txt
    | OpenWeb of (unit -> bool)       // https://<host>/<path>

type Kind =
    | App
    | Document
    | Web

type Grant = private { Target: string; mutable Run: (unit -> bool) option } // None once revoked

type Provider = private { Grants: ResizeArray<Grant>; mutable Shut: bool }

let maxGrants = 64
let maxTarget = 1024
let private maxAppId = 128
let private maxFileName = 128
let private maxHost = 253
let private maxLabel = 63

// ------------------------------------------------------------------ targets
// The same language as RbtShell.fs, which runs in the guest and proves nothing here.

let private isDigit (c: char) = c >= '0' && c <= '9'
let private isLower (c: char) = c >= 'a' && c <= 'z'
let private isAlnum (c: char) = isDigit c || isLower c || (c >= 'A' && c <= 'Z')

let private hasPrefix (s: string) (prefix: string) =
    let mutable same = s.Length > prefix.Length
    let mutable i = 0
    while same && i < prefix.Length do
        same <- s.[i] = prefix.[i]
        i <- i + 1
    same

/// Letters and digits, with single '.', '-' or '_' between them.
let private isAppId (s: string) first =
    let mutable ok = s.Length - first <= maxAppId
    let mutable separated = true
    for i = first to s.Length - 1 do
        let c = s.[i]
        if isAlnum c then separated <- false
        elif (c = '.' || c = '-' || c = '_') && not separated then separated <- true
        else ok <- false
    ok && not separated

/// Whether [first, last) names a DOS device. Windows ignores case, everything from the first dot
/// on, and spaces before it.
let private isDevice (s: string) first last =
    let mutable stop = first
    while stop < last && s.[stop] <> '.' do stop <- stop + 1
    while stop > first && s.[stop - 1] = ' ' do stop <- stop - 1
    let isNamed (upper: string) (lower: string) =
        let mutable same = true
        for i = 0 to 2 do
            let c = s.[first + i]
            if c <> upper.[i] && c <> lower.[i] then same <- false
        same
    if stop - first = 3 then
        isNamed "CON" "con" || isNamed "PRN" "prn" || isNamed "AUX" "aux" || isNamed "NUL" "nul"
    elif stop - first = 4 then isDigit s.[first + 3] && (isNamed "COM" "com" || isNamed "LPT" "lpt")
    else false

/// A file name with the extension .txt and no path.
let private isFileName (s: string) first =
    let stem = s.Length - 4
    if stem <= first || s.Length - first > maxFileName
       || s.[stem] <> '.' || s.[stem + 1] <> 't' || s.[stem + 2] <> 'x' || s.[stem + 3] <> 't' then false
    else
        let mutable ok = true
        let mutable previous = '.'
        for i = first to stem - 1 do
            let c = s.[i]
            if c = '.' then (if previous = '.' || previous = ' ' then ok <- false)
            elif c = ' ' then (if previous = '.' then ok <- false)
            elif not (isAlnum c || c = '-' || c = '_' || c = '(' || c = ')') then ok <- false
            previous <- c
        ok && previous <> '.' && previous <> ' ' && not (isDevice s first stem)

/// One DNS label in [first, last).
let private isLabel (s: string) first last =
    let mutable ok = last > first && last - first <= maxLabel && s.[first] <> '-' && s.[last - 1] <> '-'
    for i = first to last - 1 do
        if not (isLower s.[i] || isDigit s.[i] || s.[i] = '-') then ok <- false
    ok

/// The end of a DNS name of two or more labels that starts at first, or -1. The last label starts
/// with a letter, which excludes every form of IPv4 address.
let private hostEnd (s: string) first =
    let mutable ok = true
    let mutable labels = 0
    let mutable start = first
    let mutable i = first
    while i < s.Length && s.[i] <> '/' do
        if s.[i] = '.' then
            if not (isLabel s start i) then ok <- false
            labels <- labels + 1
            start <- i + 1
        i <- i + 1
    if ok && labels > 0 && i < s.Length && isLabel s start i && isLower s.[start] && i - first <= maxHost then i
    else -1

/// RFC 3986 pchar without '%': an escape could hide a separator or a dot segment.
let private isPathChar (c: char) =
    isAlnum c || c = '-' || c = '.' || c = '_' || c = '~' || c = '!' || c = '$' || c = '&' || c = '\''
    || c = '(' || c = ')' || c = '*' || c = '+' || c = ',' || c = ';' || c = '=' || c = ':' || c = '@'

/// A path from its first '/', without dot segments, and with an empty segment only at the end.
let private isPath (s: string) first =
    let mutable ok = true
    let mutable start = first + 1
    for i = first + 1 to s.Length do
        if i = s.Length || s.[i] = '/' then
            let size = i - start
            if size = 0 then (if i < s.Length then ok <- false)
            elif size = 1 && s.[start] = '.' then ok <- false
            elif size = 2 && s.[start] = '.' && s.[start + 1] = '.' then ok <- false
            start <- i + 1
        elif not (isPathChar s.[i]) then ok <- false
    ok

/// What a canonical target names. None for any other text.
let kindOf (target: string) : Kind option =
    if target.Length > maxTarget then None
    elif hasPrefix target "rbt-app:" then (if isAppId target 8 then Some App else None)
    elif hasPrefix target "C:\\Documents\\" then (if isFileName target 13 then Some Document else None)
    elif hasPrefix target "https://" then
        let path = hostEnd target 8
        if path >= 0 && isPath target path then Some Web else None
    else None

// ------------------------------------------------------------------- grants
let create () : Provider = { Grants = ResizeArray<Grant>(); Shut = false }

/// Withdraw a grant. An activation that is already running still reports its own result.
let revoke (grant: Grant) : unit = grant.Run <- None

/// Withdraw every grant, for good.
let shut (p: Provider) : unit =
    p.Shut <- true
    for i = 0 to p.Grants.Count - 1 do revoke p.Grants.[i]
    p.Grants.Clear()

/// Let the process open one exact target. None if the target is not canonical, is not of the
/// activation's kind or is already granted, or if the provider is full or shut.
let bind (p: Provider) (target: string) (activation: Activation) : Grant option =
    let mutable taken = false
    let mutable i = 0
    while i < p.Grants.Count do
        let g = p.Grants.[i]
        if Option.isNone g.Run then p.Grants.RemoveAt i
        else
            if g.Target = target then taken <- true
            i <- i + 1
    let run =
        match kindOf target, activation with
        | Some App, LaunchApp run -> Some run
        | Some Document, OpenDocument run -> Some run
        | Some Web, OpenWeb run -> Some run
        | _ -> None
    if p.Shut || taken || p.Grants.Count >= maxGrants || Option.isNone run then None
    else
        let grant = { Target = target; Run = run }
        p.Grants.Add grant
        Some grant

// ----------------------------------------------------------------- requests
let private matches (target: string) (request: byte[]) length =
    let mutable same = target.Length = length
    let mutable i = 0
    while same && i < length do
        same <- int target.[i] = int request.[i]
        i <- i + 1
    same

/// Serve one request: the first `length` bytes, already copied out of the guest. Granted targets
/// are canonical, so an equal request is too. True only if a live grant's activation succeeded.
let activate (p: Provider) (request: byte[]) (length: int) : bool =
    if length <= 0 || length > maxTarget || length > request.Length then false
    else
        let mutable run : (unit -> bool) option = None
        for i = 0 to p.Grants.Count - 1 do
            let g = p.Grants.[i]
            if Option.isSome g.Run && matches g.Target request length then run <- g.Run
        // The callback may bind and revoke, so the grants are no longer in use here.
        match run with
        | None -> false
        | Some run -> run ()
