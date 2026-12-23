#r "/home/dave/.nuget/packages/rbt.unicode.core/0.1.7/lib/net10.0/Rbt.Unicode.Core.dll"
#r "/home/dave/.nuget/packages/rbt.bidi.core/0.1.7/lib/net10.0/Rbt.Bidi.Core.dll"
#r "/home/dave/.nuget/packages/rbt.opentype.core/0.1.7/lib/net10.0/Rbt.OpenType.Core.dll"
#r "/home/dave/.nuget/packages/rbt.shaper.core/0.1.7/lib/net10.0/Rbt.Shaper.Core.dll"
#r "/home/dave/.nuget/packages/rbt.text.engine/0.1.7/lib/net10.0/Rbt.Text.Engine.dll"
#r "/home/dave/.nuget/packages/rbt.image/0.1.6/lib/net10.0/Rbt.Image.dll"
#r "/home/dave/.nuget/packages/rbt.renderer/0.1.17/lib/net10.0/Rbt.Renderer.dll"
#load "../user/browser/BrowserApp.fs"

open System
open System.IO
open System.IO.Compression
open BrowserApp

let mutable passed = 0
let mutable failed = 0

let check (name: string) (cond: bool) =
    if cond then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s" name

let checkEq<'T when 'T : equality> (name: string) (actual: 'T) (expected: 'T) =
    if actual = expected then
        passed <- passed + 1
    else
        failed <- failed + 1
        eprintfn "FAIL: %s (expected=%A, actual=%A)" name expected actual

// ---- Minimal wire encoders/decoders for host-side round-trip testing --------

let wrByte (b: ResizeArray<byte>) (v: int) = b.Add (byte (v &&& 0xFF))
let wrBool (b: ResizeArray<byte>) (v: bool) = b.Add (if v then 1uy else 0uy)
let wrInt (b: ResizeArray<byte>) (v: int) =
    b.Add (byte (v &&& 0xFF))
    b.Add (byte ((v >>> 8) &&& 0xFF))
    b.Add (byte ((v >>> 16) &&& 0xFF))
    b.Add (byte ((v >>> 24) &&& 0xFF))
let wrFloat (b: ResizeArray<byte>) (v: float) =
    let bits = BitConverter.DoubleToInt64Bits v
    for s = 0 to 7 do b.Add (byte ((bits >>> (s * 8)) &&& 0xFFL))
let wrStr (b: ResizeArray<byte>) (s: string) =
    wrInt b s.Length
    for i = 0 to s.Length - 1 do
        let cu = int s.[i]
        b.Add (byte (cu &&& 0xFF))
        b.Add (byte ((cu >>> 8) &&& 0xFF))
let wrBytes (b: ResizeArray<byte>) (bs: byte[]) =
    wrInt b bs.Length
    for i = 0 to bs.Length - 1 do b.Add bs.[i]

type Rd(data: byte[]) =
    let mutable p = 0
    member _.Byte() =
        let v = int data.[p]
        p <- p + 1
        v
    member _.Bool() =
        match p with
        | _ ->
            let v = int data.[p]
            p <- p + 1
            v <> 0
    member _.Int() =
        let v =
            int data.[p]
            ||| (int data.[p + 1] <<< 8)
            ||| (int data.[p + 2] <<< 16)
            ||| (int data.[p + 3] <<< 24)
        p <- p + 4
        v
    member _.Float() =
        let mutable bits = 0L
        for s = 0 to 7 do bits <- bits ||| (int64 data.[p + s] <<< (s * 8))
        p <- p + 8
        BitConverter.Int64BitsToDouble bits
    member this.Str() =
        let n = this.Int()
        let cs = Array.zeroCreate<char> n
        for i = 0 to n - 1 do
            let lo = int data.[p + i * 2]
            let hi = int data.[p + i * 2 + 1]
            cs.[i] <- char (lo ||| (hi <<< 8))
        p <- p + n * 2
        String(cs)
    member this.Bytes() =
        let n = this.Int()
        let out = Array.zeroCreate<byte> n
        Array.blit data p out 0 n
        p <- p + n
        out
    member _.Done = p = data.Length

let wrIdbKey (b: ResizeArray<byte>) (k: IdbKey) =
    match k with
    | KNumber n -> wrByte b 0; wrFloat b n
    | KDate n -> wrByte b 1; wrFloat b n
    | KString s -> wrByte b 2; wrStr b s
    | KBinary bs -> wrByte b 3; wrBytes b bs
    | KArray xs ->
        wrByte b 4
        wrInt b xs.Length
        for x in xs do
            match x with
            | KNumber n -> wrByte b 0; wrFloat b n
            | KString s -> wrByte b 2; wrStr b s
            | _ -> failwith "unsupported nested key in test helper"

let rdIdbKey (r: Rd) : IdbKey =
    match r.Byte() with
    | 0 -> KNumber (r.Float())
    | 1 -> KDate (r.Float())
    | 2 -> KString (r.Str())
    | 3 -> KBinary (r.Bytes())
    | t -> failwithf "unexpected idb key tag %d" t

let wrKeyOpt (b: ResizeArray<byte>) (k: IdbKey option) =
    match k with
    | None -> wrByte b 0
    | Some key -> wrByte b 1; wrIdbKey b key

let wrRange (b: ResizeArray<byte>) (lo: IdbKey option) (hi: IdbKey option) (loOpen: bool) (hiOpen: bool) =
    wrKeyOpt b lo
    wrKeyOpt b hi
    wrBool b loOpen
    wrBool b hiOpen

let call (st: HostQueryState) (build: ResizeArray<byte> -> unit) : byte[] * byte[] option =
    let req = ResizeArray<byte>()
    build req
    match dispatchHostQuery st (req.ToArray()) with
    | Some res -> res
    | None -> failwith "expected dispatchHostQuery to handle tag"

let makeTestState (ns: string) (allowOrigin: string) =
    let fetchUrl (url: string) =
        if not (url.StartsWith(allowOrigin)) then
            Error ("blocked cross-origin url: " + url)
        elif url.EndsWith("/app.js") then
            Ok (url, 200, "application/javascript", Text.Encoding.UTF8.GetBytes("console.log('ok');"))
        elif url.EndsWith("/missing.js") then
            Ok (url, 404, "text/plain", [||])
        else
            Error "not found"
    let noHwRng _ _ = false
    let noExtImg _ = None
    createHostQueryState ns fetchUrl noHwRng noExtImg

let rectPath (x: float) (y: float) (w: float) (h: float) =
    [ (0, x, y); (1, x + w, y); (1, x + w, y + h); (1, x, y + h); (4, 0.0, 0.0) ]

let wrPath (b: ResizeArray<byte>) (segs: (int * float * float) list) =
    wrInt b segs.Length
    for (tag, x, y) in segs do
        wrByte b tag
        if tag <> 4 then
            wrFloat b x
            wrFloat b y

// ============================================================================
// 0. Raised limits sanity
// ============================================================================

checkEq "SubresourceMaxBytes is 4 MiB" SubresourceMaxBytes (4 * 1024 * 1024)
checkEq "FetchedCacheCap is 256" FetchedCacheCap 256
checkEq "DecodedImagesCap is 64" DecodedImagesCap 64
checkEq "MaxVmTurns is 64" MaxVmTurns 64
checkEq "MaxRenderPasses is 8" MaxRenderPasses 8

// ============================================================================
// 1. Tag 15: external <script> fetch (allowed vs blocked vs HTTP 404)
// ============================================================================

let stA = makeTestState "/profiles/pwa/app/personal/gen1" "https://excalidraw.com"
let (jsHdr, jsBody) = call stA (fun b -> wrByte b 15; wrStr b "https://excalidraw.com/assets/app.js")
let jsR = Rd(jsHdr)
checkEq "tag 15 allowed tag=10" (jsR.Byte()) 10
checkEq "tag 15 allowed chain=0" (jsR.Int()) 0
checkEq "tag 15 allowed effectiveUrl" (jsR.Str()) "https://excalidraw.com/assets/app.js"
check "tag 15 allowed body matches" (jsBody = Some (Text.Encoding.UTF8.GetBytes("console.log('ok');")))
check "tag 15 sets SubresourceChanged" stA.SubresourceChanged

let (blkHdr, blkBody) = call stA (fun b -> wrByte b 15; wrStr b "https://evil.example/tracker.js")
let blkR = Rd(blkHdr)
checkEq "tag 15 blocked tag=2" (blkR.Byte()) 2
check "tag 15 blocked has message" ((blkR.Str()).Contains("blocked cross-origin"))
check "tag 15 blocked body=None" blkBody.IsNone

let (nfHdr, _) = call stA (fun b -> wrByte b 15; wrStr b "https://excalidraw.com/missing.js")
let nfR = Rd(nfHdr)
checkEq "tag 15 404 tag=2" (nfR.Byte()) 2
check "tag 15 404 mentions 404" ((nfR.Str()).Contains("404"))

// ============================================================================
// 2. Tag 17: URL component parsing (parts 1..10)
// ============================================================================

let urlPart (url: string) (part: int) =
    let (hdr, _) = call stA (fun b -> wrByte b 17; wrStr b url; wrInt b part)
    let r = Rd(hdr)
    checkEq (sprintf "tag 17 reply tag for part %d" part) (r.Byte()) 1
    let s = r.Str()
    check (sprintf "tag 17 no trailing bytes part %d" part) r.Done
    s

let testUrl = "HTTPS://User@EXCALIDRAW.COM:443/app/board?room=42#canvas"
checkEq "url part 1 href" (urlPart testUrl 1) testUrl
checkEq "url part 2 protocol" (urlPart testUrl 2) "https:"
checkEq "url part 3 host (default port stripped)" (urlPart testUrl 3) "excalidraw.com"
checkEq "url part 4 hostname" (urlPart testUrl 4) "excalidraw.com"
checkEq "url part 5 port (default stripped)" (urlPart testUrl 5) ""
checkEq "url part 6 pathname" (urlPart testUrl 6) "/app/board"
checkEq "url part 7 search" (urlPart testUrl 7) "?room=42"
checkEq "url part 8 hash" (urlPart testUrl 8) "#canvas"
checkEq "url part 9 origin" (urlPart testUrl 9) "https://excalidraw.com"
checkEq "url part 10 origin domain" (urlPart testUrl 10) "excalidraw.com"

let customUrl = "http://[::1]:8080"
checkEq "ipv6 origin" (urlPart customUrl 9) "http://[::1]:8080"
checkEq "ipv6 host" (urlPart customUrl 3) "[::1]:8080"
checkEq "ipv6 hostname" (urlPart customUrl 4) "[::1]"
checkEq "ipv6 port" (urlPart customUrl 5) "8080"
checkEq "ipv6 empty path -> /" (urlPart customUrl 6) "/"
checkEq "file origin null" (urlPart "file:///tmp/index.html" 9) "null"
checkEq "invalid url part 9 empty" (urlPart "not-a-url" 9) ""

// ============================================================================
// 3. Tag 18: CSS media queries
// ============================================================================

let mq (q: string) (w: float) (h: float) =
    let (hdr, _) = call stA (fun b -> wrByte b 18; wrStr b q; wrFloat b w; wrFloat b h)
    let r = Rd(hdr)
    checkEq (sprintf "tag 18 reply tag for %s" q) (r.Byte()) 14
    r.Bool()

check "mq screen true" (mq "screen" 1280.0 800.0)
check "mq all true" (mq "all" 1280.0 800.0)
check "mq print false" (not (mq "print" 1280.0 800.0))
check "mq not print true" (mq "not print" 1280.0 800.0)
check "mq not screen false" (not (mq "not screen" 1280.0 800.0))
check "mq only screen true" (mq "only screen" 1280.0 800.0)
check "mq comma list screen, print" (mq "print, screen" 1280.0 800.0)
check "mq min-width px hit" (mq "(min-width: 768px)" 1280.0 800.0)
check "mq min-width px miss" (not (mq "(min-width: 1400px)" 1280.0 800.0))
check "mq max-width px hit" (mq "(max-width: 1280px)" 1280.0 800.0)
check "mq max-width px miss" (not (mq "(max-width: 640px)" 1280.0 800.0))
check "mq min-width em hit" (mq "(min-width: 40em)" 1280.0 800.0)
check "mq min-width em miss" (not (mq "(min-width: 100em)" 1280.0 800.0))
check "mq range width >= 800px" (mq "screen and (width >= 800px)" 1280.0 800.0)
check "mq range width < 800px" (not (mq "(width < 800px)" 1280.0 800.0))
check "mq prefers-color-scheme light" (mq "(prefers-color-scheme: light)" 1280.0 800.0)
check "mq prefers-color-scheme dark false" (not (mq "(prefers-color-scheme: dark)" 1280.0 800.0))
check "mq orientation landscape" (mq "(orientation: landscape)" 1280.0 800.0)
check "mq orientation portrait" (mq "(orientation: portrait)" 400.0 800.0)
check "mq compound and" (mq "screen and (min-width: 600px) and (max-width: 1300px)" 1280.0 800.0)

// ============================================================================
// 4. Tag 40: WebStorage (localStorage / sessionStorage / OpStorageSync / isolation)
// ============================================================================

let stB = makeTestState "/profiles/pwa/app/work/gen1" "https://excalidraw.com"

let storageSet (st: HostQueryState) (sess: bool) (origin: string) (k: string) (v: string) =
    let (hdr, _) = call st (fun b -> wrByte b 40; wrByte b 18; wrBool b sess; wrStr b origin; wrStr b k; wrStr b v)
    let r = Rd(hdr)
    if r.Byte() = 9 then Ok (r.Float()) else Error (r.Str(), r.Str())

let storageGet (st: HostQueryState) (sess: bool) (origin: string) (k: string) =
    let (hdr, _) = call st (fun b -> wrByte b 40; wrByte b 17; wrBool b sess; wrStr b origin; wrStr b k)
    let r = Rd(hdr)
    checkEq "storage get ok" (r.Byte()) 9
    if r.Bool() then Some (r.Str()) else None

let storageLen (st: HostQueryState) (sess: bool) (origin: string) =
    let (hdr, _) = call st (fun b -> wrByte b 40; wrByte b 21; wrBool b sess; wrStr b origin)
    let r = Rd(hdr)
    checkEq "storage len ok" (r.Byte()) 9
    r.Int()

let storageKey (st: HostQueryState) (sess: bool) (origin: string) (idx: int) =
    let (hdr, _) = call st (fun b -> wrByte b 40; wrByte b 22; wrBool b sess; wrStr b origin; wrInt b idx)
    let r = Rd(hdr)
    checkEq "storage key ok" (r.Byte()) 9
    if r.Bool() then Some (r.Str()) else None

let storageKeys (st: HostQueryState) (sess: bool) (origin: string) =
    let (hdr, _) = call st (fun b -> wrByte b 40; wrByte b 23; wrBool b sess; wrStr b origin)
    let r = Rd(hdr)
    checkEq "storage keys ok" (r.Byte()) 9
    let n = r.Int()
    [| for _ in 1 .. n -> r.Str() |]

let storageRemove (st: HostQueryState) (sess: bool) (origin: string) (k: string) =
    let (hdr, _) = call st (fun b -> wrByte b 40; wrByte b 19; wrBool b sess; wrStr b origin; wrStr b k)
    let r = Rd(hdr)
    checkEq "storage remove ok" (r.Byte()) 9
    r.Float()

let storageClear (st: HostQueryState) (sess: bool) (origin: string) =
    let (hdr, _) = call st (fun b -> wrByte b 40; wrByte b 20; wrBool b sess; wrStr b origin)
    let r = Rd(hdr)
    checkEq "storage clear ok" (r.Byte()) 9
    r.Float()

let storageSync (st: HostQueryState) (sess: bool) (origin: string) (known: float) =
    let (hdr, _) = call st (fun b -> wrByte b 40; wrByte b 24; wrBool b sess; wrStr b origin; wrFloat b known)
    let r = Rd(hdr)
    checkEq "storage sync ok" (r.Byte()) 9
    let upToDate = r.Bool()
    let ver = r.Float()
    if upToDate then (true, ver, [||])
    else
        let n = r.Int()
        (false, ver, [| for _ in 1 .. n -> (r.Str(), r.Str()) |])

let origin1 = "https://excalidraw.com"
let origin2 = "https://other.example"

checkEq "opaque origin rejected" (storageSet stA false "null" "k" "v") (Error ("SecurityError", "Storage requires a non-opaque origin."))
checkEq "empty origin rejected" (storageSet stA false "" "k" "v") (Error ("SecurityError", "Storage requires a non-opaque origin."))

checkEq "set theme=dark v1" (storageSet stA false origin1 "theme" "dark") (Ok 1.0)
checkEq "set lang=en v2" (storageSet stA false origin1 "lang" "en") (Ok 2.0)
checkEq "get theme" (storageGet stA false origin1 "theme") (Some "dark")
checkEq "get missing" (storageGet stA false origin1 "nope") None
checkEq "localStorage len=2" (storageLen stA false origin1) 2
checkEq "localStorage keys sorted" (storageKeys stA false origin1) [| "lang"; "theme" |]
checkEq "localStorage key(0)" (storageKey stA false origin1 0) (Some "lang")
checkEq "localStorage key(1)" (storageKey stA false origin1 1) (Some "theme")
checkEq "localStorage key(9)" (storageKey stA false origin1 9) None

// OpStorageSync handshake
let (sync1Up, sync1Ver, sync1Data) = storageSync stA false origin1 -1.0
check "sync stale returns full dump" (not sync1Up)
checkEq "sync version is 2.0" sync1Ver 2.0
checkEq "sync data matches" sync1Data [| ("lang", "en"); ("theme", "dark") |]
let (sync2Up, sync2Ver, _) = storageSync stA false origin1 2.0
check "sync fresh returns upToDate" sync2Up
checkEq "sync fresh version 2.0" sync2Ver 2.0

// sessionStorage vs localStorage & multi-origin & per-profile isolation
checkEq "sessionStorage isolated" (storageGet stA true origin1 "theme") None
checkEq "set session token" (storageSet stA true origin1 "tok" "abc") (Ok 1.0)
checkEq "get session token" (storageGet stA true origin1 "tok") (Some "abc")
checkEq "other origin isolated" (storageGet stA false origin2 "theme") None
checkEq "other profile isolated" (storageGet stB false origin1 "theme") None
checkEq "other profile set theme=light v1" (storageSet stB false origin1 "theme" "light") (Ok 1.0)
checkEq "profile A unaffected" (storageGet stA false origin1 "theme") (Some "dark")
checkEq "profile B sees light" (storageGet stB false origin1 "theme") (Some "light")

// Remove & Clear
checkEq "remove lang v3" (storageRemove stA false origin1 "lang") 3.0
checkEq "len after remove" (storageLen stA false origin1) 1
checkEq "clear v4" (storageClear stA false origin1) 4.0
checkEq "len after clear" (storageLen stA false origin1) 0

// ============================================================================
// 5. Tag 40: IndexedDB (open/begin/createStore/put/getAll/cursor/commit/abort/delete)
// ============================================================================

let idbOpen (st: HostQueryState) (origin: string) (name: string) =
    let (hdr, _) = call st (fun b -> wrByte b 40; wrByte b 1; wrStr b origin; wrStr b name)
    let r = Rd(hdr)
    checkEq "idb open ok" (r.Byte()) 9
    let cid = r.Int()
    let ver = r.Float()
    let n = r.Int()
    let stores =
        [| for _ in 1 .. n ->
            let sn = r.Str()
            let kpTag = r.Byte()
            let kp =
                match kpTag with
                | 0 -> NoKeyPath
                | 1 -> PathString (r.Str())
                | _ ->
                    let cnt = r.Int()
                    PathList [ for _ in 1 .. cnt -> r.Str() ]
            let autoInc = r.Bool()
            (sn, kp, autoInc) |]
    (cid, ver, stores)

let idbBegin (st: HostQueryState) (cid: int) (mode: int) (scope: string[]) (newVer: float) =
    let (hdr, _) = call st (fun b ->
        wrByte b 40; wrByte b 4; wrInt b cid; wrByte b mode
        wrInt b scope.Length
        for s in scope do wrStr b s
        wrFloat b newVer)
    let r = Rd(hdr)
    if r.Byte() = 9 then Ok (r.Int()) else Error (r.Str(), r.Str())

let idbCreateStore (st: HostQueryState) (txId: int) (name: string) (autoInc: bool) =
    let (hdr, _) = call st (fun b -> wrByte b 40; wrByte b 7; wrInt b txId; wrStr b name; wrByte b 0; wrBool b autoInc)
    let r = Rd(hdr)
    checkEq "idb createStore ok" (r.Byte()) 9

let idbPut (st: HostQueryState) (txId: int) (store: string) (keyOpt: IdbKey option) (value: byte[]) (noOverwrite: bool) =
    let (hdr, _) = call st (fun b ->
        wrByte b 40; wrByte b 9; wrInt b txId; wrStr b store
        wrKeyOpt b keyOpt; wrBytes b value; wrBool b noOverwrite)
    let r = Rd(hdr)
    if r.Byte() = 9 then Ok (rdIdbKey r) else Error (r.Str(), r.Str())

let idbCommit (st: HostQueryState) (txId: int) =
    let (hdr, _) = call st (fun b -> wrByte b 40; wrByte b 5; wrInt b txId)
    let r = Rd(hdr)
    checkEq "idb commit ok" (r.Byte()) 9

let idbAbort (st: HostQueryState) (txId: int) =
    let (hdr, _) = call st (fun b -> wrByte b 40; wrByte b 6; wrInt b txId)
    let r = Rd(hdr)
    checkEq "idb abort ok" (r.Byte()) 9

let idbGetAllRecords (st: HostQueryState) (txId: int) (store: string) (lo: IdbKey option) (hi: IdbKey option) (count: int) =
    let (hdr, _) = call st (fun b ->
        wrByte b 40; wrByte b 11; wrInt b txId; wrStr b store
        wrRange b lo hi false false; wrInt b count; wrByte b 2)
    let r = Rd(hdr)
    checkEq "idb getAll ok" (r.Byte()) 9
    let n = r.Int()
    [| for _ in 1 .. n -> (rdIdbKey r, r.Bytes()) |]

let idbCount (st: HostQueryState) (txId: int) (store: string) =
    let (hdr, _) = call st (fun b ->
        wrByte b 40; wrByte b 12; wrInt b txId; wrStr b store; wrRange b None None false false)
    let r = Rd(hdr)
    checkEq "idb count ok" (r.Byte()) 9
    r.Int()

let idbCursor (st: HostQueryState) (txId: int) (store: string) (dir: int) (pos: IdbKey option) (target: IdbKey option) =
    let (hdr, _) = call st (fun b ->
        wrByte b 40; wrByte b 15; wrInt b txId; wrStr b store
        wrRange b None None false false; wrByte b dir; wrKeyOpt b pos; wrKeyOpt b target)
    let r = Rd(hdr)
    checkEq "idb cursor ok" (r.Byte()) 9
    if r.Bool() then Some (rdIdbKey r, r.Bytes()) else None

let (cid1, ver0, stores0) = idbOpen stA origin1 "docs"
checkEq "new db version 0" ver0 0.0
checkEq "new db 0 stores" stores0.Length 0

let txV1 = match idbBegin stA cid1 IdbModeVersionChange [||] 1.0 with Ok id -> id | Error e -> failwithf "%A" e
idbCreateStore stA txV1 "files" true
checkEq "put auto key 1" (idbPut stA txV1 "files" None [| 1uy; 2uy |] false) (Ok (KNumber 1.0))
checkEq "put auto key 2" (idbPut stA txV1 "files" None [| 3uy; 4uy |] false) (Ok (KNumber 2.0))
checkEq "put string key" (idbPut stA txV1 "files" (Some (KString "alpha")) [| 9uy |] false) (Ok (KString "alpha"))
checkEq "put noOverwrite rejects dup"
    (idbPut stA txV1 "files" (Some (KString "alpha")) [| 8uy |] true)
    (Error ("ConstraintError", "A record with the key already exists."))
idbCommit stA txV1

// Reopen and verify committed state & key ordering (number < string)
let (cid2, ver1, stores1) = idbOpen stA origin1 "docs"
checkEq "reopen version 1" ver1 1.0
checkEq "reopen has 1 store" stores1.Length 1
checkEq "reopen store name" (let (n, _, _) = stores1.[0] in n) "files"
checkEq "reopen store autoInc" (let (_, _, a) = stores1.[0] in a) true

// Profile B must NOT see Profile A's DB
let (_, verB, storesB) = idbOpen stB origin1 "docs"
checkEq "profile B db isolated version 0" verB 0.0
checkEq "profile B db isolated 0 stores" storesB.Length 0

// Read & verify ordering
let txR = match idbBegin stA cid2 IdbModeReadOnly [| "files" |] 0.0 with Ok id -> id | Error e -> failwithf "%A" e
checkEq "count=3" (idbCount stA txR "files") 3
let allRecs = idbGetAllRecords stA txR "files" None None 0
checkEq "getAll count=3" allRecs.Length 3
checkEq "getAll key[0]" (fst allRecs.[0]) (KNumber 1.0)
checkEq "getAll key[1]" (fst allRecs.[1]) (KNumber 2.0)
checkEq "getAll key[2]" (fst allRecs.[2]) (KString "alpha")
checkEq "cursor prev from none" (idbCursor stA txR "files" IdbDirPrev None None |> Option.map fst) (Some (KString "alpha"))
checkEq "cursor next after 1" (idbCursor stA txR "files" IdbDirNext (Some (KNumber 1.0)) None |> Option.map fst) (Some (KNumber 2.0))
idbCommit stA txR

// Abort must roll back writes
let txAb = match idbBegin stA cid2 IdbModeReadWrite [| "files" |] 0.0 with Ok id -> id | Error e -> failwithf "%A" e
checkEq "put in aborted tx" (idbPut stA txAb "files" (Some (KString "temp")) [| 7uy |] false) (Ok (KString "temp"))
checkEq "aborted tx sees own write" (idbCount stA txAb "files") 4
idbAbort stA txAb

let txCheck = match idbBegin stA cid2 IdbModeReadOnly [| "files" |] 0.0 with Ok id -> id | Error e -> failwithf "%A" e
checkEq "committed count unchanged after abort" (idbCount stA txCheck "files") 3
idbCommit stA txCheck

// OpDatabases & OpDeleteDatabase
let (dbsHdr, _) = call stA (fun b -> wrByte b 40; wrByte b 16; wrStr b origin1)
let dbsR = Rd(dbsHdr)
checkEq "idb databases ok" (dbsR.Byte()) 9
checkEq "idb databases count=1" (dbsR.Int()) 1
checkEq "idb databases name=docs" (dbsR.Str()) "docs"
checkEq "idb databases ver=1" (dbsR.Float()) 1.0

let (delHdr, _) = call stA (fun b -> wrByte b 40; wrByte b 2; wrStr b origin1; wrStr b "docs")
let delR = Rd(delHdr)
checkEq "idb deleteDatabase ok" (delR.Byte()) 9
checkEq "idb deleteDatabase prev ver=1" (delR.Float()) 1.0
let (_, verAfterDel, _) = idbOpen stA origin1 "docs"
checkEq "idb version after delete is 0" verAfterDel 0.0

// ============================================================================
// 6. Tag 205: per-session CookieQuery
// ============================================================================

let cookieSet (st: HostQueryState) (url: string) (v: string) =
    let (hdr, _) = call st (fun b -> wrByte b 205; wrByte b 1; wrStr b url; wrStr b v)
    checkEq "cookie set reply tag 9" hdr.[0] 9uy

let cookieGet (st: HostQueryState) (url: string) =
    let (hdr, _) = call st (fun b -> wrByte b 205; wrByte b 0; wrStr b url)
    let r = Rd(hdr)
    checkEq "cookie get reply tag 1" (r.Byte()) 1
    r.Str()

cookieSet stA "https://excalidraw.com/app" "sid=xyz123; Path=/"
cookieSet stA "https://excalidraw.com/app" "sec=top; Secure; Path=/"
cookieSet stA "https://excalidraw.com/app" "ho=nope; HttpOnly; Path=/"
checkEq "https gets non-HttpOnly cookies" (cookieGet stA "https://excalidraw.com/app") "sid=xyz123; sec=top"
checkEq "http omits Secure cookie" (cookieGet stA "http://excalidraw.com/app") "sid=xyz123"
checkEq "other origin gets no cookies" (cookieGet stA "https://other.example/") ""
checkEq "profile B cookie jar isolated" (cookieGet stB "https://excalidraw.com/app") ""
cookieSet stA "https://excalidraw.com/app" "sid=deleted; Max-Age=0; Path=/"
checkEq "Max-Age=0 deletes cookie" (cookieGet stA "https://excalidraw.com/app") "sec=top"

// ============================================================================
// 7. Tag 204: RandomBytesQuery
// ============================================================================

let (rngHdr, rngBody) = call stA (fun b -> wrByte b 204; wrInt b 32)
checkEq "rng reply tag 10" rngHdr.[0] 10uy
let rnd1 = match rngBody with Some b -> b | None -> [||]
checkEq "rng length 32" rnd1.Length 32
check "rng non-zero bytes" (rnd1 |> Array.exists (fun x -> x <> 0uy))

let (_, rngBody2) = call stA (fun b -> wrByte b 204; wrInt b 32)
let rnd2 = match rngBody2 with Some b -> b | None -> [||]
check "rng advances state across calls" (rnd1 <> rnd2)

let (rngBad, _) = call stA (fun b -> wrByte b 204; wrInt b 65537)
checkEq "rng over limit returns error tag 2" rngBad.[0] 2uy
let (rngZero, _) = call stA (fun b -> wrByte b 204; wrInt b 0)
checkEq "rng zero returns error tag 2" rngZero.[0] 2uy

// ============================================================================
// 8. Tag 206: DecompressQuery (deflate-raw / deflate / gzip)
// ============================================================================

let samplePayload = Text.Encoding.UTF8.GetBytes("Hello Excalidraw on rbt-os! " + String.replicate 16 "0123456789abcdef")

let compressRaw (src: byte[]) =
    use ms = new MemoryStream()
    (use ds = new DeflateStream(ms, CompressionMode.Compress, true)
     ds.Write(src, 0, src.Length))
    ms.ToArray()

let compressZlib (src: byte[]) =
    use ms = new MemoryStream()
    (use zs = new ZLibStream(ms, CompressionMode.Compress, true)
     zs.Write(src, 0, src.Length))
    ms.ToArray()

let compressGzip (src: byte[]) =
    use ms = new MemoryStream()
    (use gs = new GZipStream(ms, CompressionMode.Compress, true)
     gs.Write(src, 0, src.Length))
    ms.ToArray()

let checkDecompress (fmt: string) (compressed: byte[]) =
    let (hdr, body) = call stA (fun b -> wrByte b 206; wrStr b fmt; wrBytes b compressed)
    checkEq ("decompress " + fmt + " tag=10") hdr.[0] 10uy
    checkEq ("decompress " + fmt + " bytes") body (Some samplePayload)

checkDecompress "deflate-raw" (compressRaw samplePayload)
checkDecompress "deflate" (compressZlib samplePayload)
checkDecompress "gzip" (compressGzip samplePayload)

let (badFmtHdr, _) = call stA (fun b -> wrByte b 206; wrStr b "br"; wrBytes b [| 1uy; 2uy |])
checkEq "decompress unsupported format -> error tag 2" badFmtHdr.[0] 2uy

let (badGzHdr, _) = call stA (fun b -> wrByte b 206; wrStr b "gzip"; wrBytes b [| 0uy; 1uy; 2uy |])
checkEq "decompress short gzip -> error tag 2" badGzHdr.[0] 2uy

// ============================================================================
// 9. Tag 27 / 28 / 29: CanvasWire (Fill / Clear / Stroke / PutImageData / Image / Text / Reset)
// ============================================================================

let (fillHdr, _) = call stA (fun b ->
    wrByte b 27; wrBool b true; wrInt b 1
    // Paint op: node=7, 20x20, identity, 0 clips, Fill red rect (2,2,10,10)
    wrByte b 1; wrInt b 7; wrInt b 20; wrInt b 20
    wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0; wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0
    wrInt b 0 // clips
    wrByte b 0 // Drawing.Fill
    wrPath b (rectPath 2.0 2.0 10.0 10.0)
    wrBool b false // NonZero
    wrByte b 255; wrByte b 0; wrByte b 0; wrByte b 255)
checkEq "canvas fill reply tag 9" fillHdr.[0] 9uy

let (pixHdr, pixBody) = call stA (fun b ->
    wrByte b 28; wrInt b 7; wrInt b 20; wrInt b 20
    wrInt b 0; wrInt b 0; wrInt b 20; wrInt b 20)
checkEq "canvas readPixels tag 10" pixHdr.[0] 10uy
let rgba = match pixBody with Some b -> b | None -> [||]
checkEq "canvas readPixels len=1600" rgba.Length (20 * 20 * 4)
let pxAt x y =
    let i = (y * 20 + x) * 4
    (rgba.[i], rgba.[i + 1], rgba.[i + 2], rgba.[i + 3])
checkEq "canvas inside red rect (5,5)" (pxAt 5 5) (255uy, 0uy, 0uy, 255uy)
checkEq "canvas outside red rect (0,0)" (pxAt 0 0) (0uy, 0uy, 0uy, 0uy)

// Clear (4,4,4,4) + Text op (no desync)
let (clrHdr, _) = call stA (fun b ->
    wrByte b 27; wrBool b true; wrInt b 2
    // Op 1: Clear
    wrByte b 1; wrInt b 7; wrInt b 20; wrInt b 20
    wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0; wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0
    wrInt b 0
    wrByte b 2 // Drawing.Clear
    wrPath b (rectPath 4.0 4.0 4.0 4.0)
    // Op 2: Text (1 run, 0 glyphs, no pen)
    wrByte b 1; wrInt b 7; wrInt b 20; wrInt b 20
    wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0; wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0
    wrInt b 0
    wrByte b 4 // Drawing.Text
    wrInt b 1
    wrFloat b 12.0; wrInt b 1; wrInt b 400; wrInt b 0
    wrByte b 0; wrByte b 0; wrByte b 0; wrByte b 255
    wrBool b false)
checkEq "canvas clear+text reply tag 9" clrHdr.[0] 9uy
let (_, pixBody2) = call stA (fun b ->
    wrByte b 28; wrInt b 7; wrInt b 20; wrInt b 20
    wrInt b 5; wrInt b 5; wrInt b 1; wrInt b 1)
checkEq "canvas cleared pixel (5,5) transparent" pixBody2 (Some [| 0uy; 0uy; 0uy; 0uy |])

// PutImageData (1x1 green pixel at 15,15) + CopyImage from canvas -7 to canvas 8
let (imgHdr, _) = call stA (fun b ->
    wrByte b 27; wrBool b true; wrInt b 2
    // PutImageData on node 7
    wrByte b 1; wrInt b 7; wrInt b 20; wrInt b 20
    wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0; wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0
    wrInt b 0
    wrByte b 5 // Drawing.PutImageData
    wrInt b 1; wrInt b 1; wrInt b 15; wrInt b 15
    wrInt b 0; wrInt b 0; wrInt b 1; wrInt b 1
    wrBytes b [| 0uy; 255uy; 0uy; 255uy |]
    // Blit canvas -7 -> canvas 8
    wrByte b 1; wrInt b 8; wrInt b 20; wrInt b 20
    wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0; wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0
    wrInt b 0
    wrByte b 3 // Drawing.Image
    wrInt b (-7)
    wrFloat b 0.0; wrFloat b 0.0; wrFloat b 20.0; wrFloat b 20.0
    wrFloat b 0.0; wrFloat b 0.0; wrFloat b 20.0; wrFloat b 20.0
    wrBool b false; wrFloat b 1.0)
checkEq "canvas putImageData+blit reply tag 9" imgHdr.[0] 9uy
let (_, greenPx) = call stA (fun b ->
    wrByte b 28; wrInt b 8; wrInt b 20; wrInt b 20
    wrInt b 15; wrInt b 15; wrInt b 1; wrInt b 1)
checkEq "canvas blitted green pixel (15,15)" greenPx (Some [| 0uy; 255uy; 0uy; 255uy |])

// Reset removes canvas
check "canvas 7 present before reset" (tryGetCanvasFramebuffer stA 7).IsSome
let (rstHdr, _) = call stA (fun b ->
    wrByte b 27; wrBool b true; wrInt b 1
    wrByte b 0; wrInt b 7)
checkEq "canvas reset reply tag 9" rstHdr.[0] 9uy
check "canvas 7 removed after reset" (tryGetCanvasFramebuffer stA 7).IsNone

// Tag 29 clean error
let (urlHdr, _) = call stA (fun b ->
    wrByte b 29; wrInt b 8; wrInt b 20; wrInt b 20; wrStr b "image/png")
checkEq "canvas toDataUrl returns clean error tag 2" urlHdr.[0] 2uy

// Positive-ID canvas-to-canvas Drawing.Image blit (matches CanvasBacking.fs:546)
let (posBlitHdr, _) = call stA (fun b ->
    wrByte b 27; wrBool b true; wrInt b 2
    // Fill canvas #10 (16x16) with solid red
    wrByte b 1; wrInt b 10; wrInt b 16; wrInt b 16
    wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0; wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0
    wrInt b 0
    wrByte b 0 // Drawing.Fill
    wrPath b (rectPath 0.0 0.0 16.0 16.0)
    wrBool b false
    wrByte b 255; wrByte b 0; wrByte b 0; wrByte b 255
    // Blit canvas #10 (POSITIVE srcId=10) onto canvas #20 (16x16)
    wrByte b 1; wrInt b 20; wrInt b 16; wrInt b 16
    wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0; wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0
    wrInt b 0
    wrByte b 3 // Drawing.Image
    wrInt b 10
    wrFloat b 0.0; wrFloat b 0.0; wrFloat b 16.0; wrFloat b 16.0
    wrFloat b 0.0; wrFloat b 0.0; wrFloat b 16.0; wrFloat b 16.0
    wrBool b false; wrFloat b 1.0)
checkEq "canvas positive-id blit reply tag 9" posBlitHdr.[0] 9uy
let (_, redBlitPx) = call stA (fun b ->
    wrByte b 28; wrInt b 20; wrInt b 16; wrInt b 16
    wrInt b 8; wrInt b 8; wrInt b 1; wrInt b 1)
checkEq "canvas positive-id blit red pixel (8,8)" redBlitPx (Some [| 255uy; 0uy; 0uy; 255uy |])

// 1px StrokePath rectangle under 4x AA has non-zero alpha on all 4 edges
let (stkHdr, _) = call stA (fun b ->
    wrByte b 27; wrBool b true; wrInt b 1
    wrByte b 1; wrInt b 21; wrInt b 16; wrInt b 16
    wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0; wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0
    wrInt b 0
    wrByte b 1 // Drawing.Stroke
    wrPath b (rectPath 2.0 2.0 10.0 10.0)
    wrByte b 0; wrByte b 0; wrByte b 255; wrByte b 255
    wrFloat b 1.0
    wrStr b "butt"; wrStr b "miter"; wrFloat b 4.0
    wrInt b 0; wrFloat b 0.0)
checkEq "canvas 1px stroke reply tag 9" stkHdr.[0] 9uy
let (_, stkPix) = call stA (fun b ->
    wrByte b 28; wrInt b 21; wrInt b 16; wrInt b 16
    wrInt b 0; wrInt b 0; wrInt b 16; wrInt b 16)
let stkArr = match stkPix with Some b -> b | None -> [||]
let stkAlpha x y = stkArr.[(y * 16 + x) * 4 + 3]
check "canvas 1px stroke top edge alpha > 0" (stkAlpha 7 2 > 0uy)
check "canvas 1px stroke bottom edge alpha > 0" (stkAlpha 7 12 > 0uy)
check "canvas 1px stroke left edge alpha > 0" (stkAlpha 2 7 > 0uy)
check "canvas 1px stroke right edge alpha > 0" (stkAlpha 12 7 > 0uy)

// Drawing.Text decodes glyphs and invokes ResolveCanvasFont(face, ppem)
let mutable seenFont : (int * int) option = None
stA.ResolveCanvasFont <- fun face ppem -> seenFont <- Some (face, ppem); None
let (txtHdr, _) = call stA (fun b ->
    wrByte b 27; wrBool b true; wrInt b 1
    wrByte b 1; wrInt b 22; wrInt b 16; wrInt b 16
    wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0; wrFloat b 1.0; wrFloat b 0.0; wrFloat b 0.0
    wrInt b 0
    wrByte b 4 // Drawing.Text
    wrInt b 1
    wrFloat b 14.0; wrInt b 3; wrInt b 400; wrInt b 1
    wrInt b 65; wrFloat b 2.0; wrFloat b 12.0
    wrByte b 0; wrByte b 0; wrByte b 0; wrByte b 255
    wrBool b false)
checkEq "canvas text run reply tag 9" txtHdr.[0] 9uy
checkEq "canvas text invokes ResolveCanvasFont(3, 14)" seenFont (Some (3, 14))

printfn "test_browser_host_queries: %d passed, %d failed" passed failed
if failed > 0 then exit 1
