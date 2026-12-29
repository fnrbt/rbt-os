// Run: dotnet fsi --exec user/nt/test_nt_file_names.fsx
#load "NtFileNames.fs"

open System
open System.Text

let equal name expected actual =
    if expected <> actual then failwithf "%s: expected %A, got %A" name expected actual

let run name test =
    test ()
    printfn "%s PASS" name

let nameInvalid = 0xC0000033u
let nameTooLong = 0xC0000106u
let invalidEaName = 0x80000013u
let listInconsistent = 0x80000014u
let eaTooLarge = 0xC0000050u
let eaCorrupt = 0xC0000053u

let units (codes: int[]) : byte[] =
    Array.collect (fun (c: int) -> [| byte (c &&& 255); byte (c >>> 8) |]) codes

/// Unlike Encoding.Unicode, keeps unpaired surrogates.
let u (s: string) : byte[] = units (Array.map int (s.ToCharArray()))

// ---------------------------------------------------------------------------
// Case folding
// ---------------------------------------------------------------------------

run "fold is exactly Unicode 16.0.0 simple uppercase" (fun () ->
    // SHA-256 of the 65536 mapped units in order, computed from UnicodeData.txt
    // rather than from the range table.
    let folded = NtFileNames.fold (units [| 0 .. 65535 |])
    equal "digest" "7ac3b7d5470dc637b4869e0afadb980504da652cbd46a38ee8c25c7c545c6ed5"
        (Convert.ToHexString(Security.Cryptography.SHA256.HashData folded).ToLowerInvariant())
    equal "idempotent" folded (NtFileNames.fold folded))

run "fold samples" (fun () ->
    let check name from into = equal name (units into) (NtFileNames.fold (units from))
    equal "ascii" (u "AZ09[`{~.TXT") (NtFileNames.fold (u "az09[`{~.txt"))
    check "latin 1" [| 0xE9; 0xF7; 0xFF; 0xB5 |] [| 0xC9; 0xF7; 0x178; 0x39C |]
    check "no expansion" [| 0xDF; 0x149; 0xFB01 |] [| 0xDF; 0x149; 0xFB01 |]
    check "simple, not full" [| 0x1FB3 |] [| 0x1FBC |]
    check "stride" [| 0x100; 0x101; 0x102; 0x103 |] [| 0x100; 0x100; 0x102; 0x102 |]
    check "no composition" [| int 'e'; 0x301 |] [| int 'E'; 0x301 |]
    // U+10428 has an uppercase form, but it is not one code unit.
    check "surrogates" [| 0xD801; 0xDC28; 0xDC00; 0xD800 |] [| 0xD801; 0xDC28; 0xDC00; 0xD800 |]
    let original = u "abc"
    NtFileNames.fold original |> ignore
    equal "input unchanged" (u "abc") original
    equal "empty" [||] (NtFileNames.fold [||])
    equal "odd length" [| 65uy; 0uy; 97uy |] (NtFileNames.fold [| 97uy; 0uy; 97uy |]))

run "same is exact" (fun () ->
    equal "empty" true (NtFileNames.same [||] [||])
    equal "equal" true (NtFileNames.same (u "ab") (u "ab"))
    equal "case" false (NtFileNames.same (u "ab") (u "aB"))
    equal "prefix" false (NtFileNames.same (u "a") (u "ab"))
    equal "longer" false (NtFileNames.same (u "ab") (u "a")))

// ---------------------------------------------------------------------------
// Paths
// ---------------------------------------------------------------------------

let shown (path: NtFileNames.Path) =
    let text (b: byte[]) = Encoding.Unicode.GetString b
    path.Absolute, Array.map text path.Parts, text path.Stream, path.ExplicitStream, path.Trailing

let accept (path: string) expected =
    match NtFileNames.parse (u path) with
    | Ok parsed -> equal path expected (shown parsed)
    | Error status -> failwithf "%A: status %08X" path status

let rejectBytes name status (path: byte[]) =
    match NtFileNames.parse path with
    | Ok parsed -> failwithf "%s: accepted as %A" name (shown parsed)
    | Error actual -> equal name status actual

let reject (path: string) = rejectBytes (sprintf "%A" path) nameInvalid (u path)

run "paths" (fun () ->
    accept "" (false, [||], "", false, false)
    accept "\\" (true, [||], "", false, false)
    accept "a" (false, [| "a" |], "", false, false)
    accept "\\a" (true, [| "a" |], "", false, false)
    accept "a\\" (false, [| "a" |], "", false, true)
    accept "\\Dir\\b c\\File.TXT" (true, [| "Dir"; "b c"; "File.TXT" |], "", false, false)
    accept "\\a\\b\\" (true, [| "a"; "b" |], "", false, true)
    // Only Win32 strips these; to NT they are distinct names.
    accept "...\\.a\\a.\\a \\ " (false, [| "..."; ".a"; "a."; "a "; " " |], "", false, false)
    accept "\u007f\u0080\u00e9$DATA" (false, [| "\u007f\u0080\u00e9$DATA" |], "", false, false))

run "rejected paths" (fun () ->
    for path in [ "\\\\"; "\\\\a"; "a\\\\b"; "a\\\\"; "\\\\\\"
                  "."; ".."; "\\."; "\\.."; "a\\..\\b"; "a\\."; "..\\"; ".\\a"
                  "a/b"; "/"; "a*"; "a?"; "<"; ">"; "\""; "|"; "*\\a" ] do reject path
    for c in 0 .. 31 do
        reject ("a" + string (char c))
        reject (string (char c) + "\\a")
        reject ("a:s" + string (char c))
    rejectBytes "odd" nameInvalid [| 97uy |]
    rejectBytes "odd tail" nameInvalid [| 97uy; 0uy; 98uy |])

run "streams" (fun () ->
    accept "f:s" (false, [| "f" |], "s", true, false)
    accept "\\d\\f:S x" (true, [| "d"; "f" |], "S x", true, false)
    accept "f:s:$DATA" (false, [| "f" |], "s", true, false)
    accept "f:s:$dAtA" (false, [| "f" |], "s", true, false)
    accept "f::$DATA" (false, [| "f" |], "", true, false)
    accept "f::$data" (false, [| "f" |], "", true, false)
    accept "f:$DATA" (false, [| "f" |], "$DATA", true, false)
    accept ":s" (false, [||], "s", true, false)
    accept ":s:$DATA" (false, [||], "s", true, false)
    accept "::$DATA" (false, [||], "", true, false)
    accept "\\:s" (true, [||], "s", true, false)
    for path in [ ":"; "::"; "f:"; "f::"; "f:s:"; "f:::$DATA"; "f:s:$DATA:"; "f:s:t:$DATA"
                  "f:s:$DAT"; "f:s:$DATAX"; "f:s:DATA"; "f::$INDEX_ALLOCATION"; "f:s:\u0004DATA"
                  "f:s\\"; "f:s\\g"; "f::$DATA\\"; "f::$DATA\\g"; "d\\:s"; "\\\\:s"; ":s\\"
                  "f:a/b"; "f:a*"; "f:."; "f:.."; "..:s"; ".::$DATA"; "C:\\a" ] do reject path)

run "path limits" (fun () ->
    let longest = String('a', 255)
    accept longest (false, [| longest |], "", false, false)
    accept (longest + "\\" + longest + ":" + longest + ":$DATA")
        (false, [| longest; longest |], longest, true, false)
    reject (longest + "a")
    reject (longest + "a\\b")
    reject ("b\\" + longest + "a:s")
    reject ("f:" + longest + "a")
    reject ("f:" + longest + "a:$DATA")
    // 32767 units, the most which a UNICODE_STRING can count.
    let deep = String.replicate 16383 "\\a"
    match NtFileNames.parse (u (deep + "\\")) with
    | Ok path ->
        equal "deep" 16383 path.Parts.Length
        equal "deep trailing" true path.Trailing
    | Error status -> failwithf "deep: status %08X" status
    rejectBytes "65535 bytes" nameTooLong (Array.create 65535 97uy)
    rejectBytes "65536 bytes" nameTooLong (u (deep + "\\a")))

run "unpaired surrogates stay distinct" (fun () ->
    match NtFileNames.parse (units [| 0xD800; 92; 0xDC00; 58; 0xDFFF |]) with
    | Ok path ->
        equal "parts" [| units [| 0xD800 |]; units [| 0xDC00 |] |] path.Parts
        equal "stream" (units [| 0xDFFF |]) path.Stream
    | Error status -> failwithf "status %08X" status)

run "legal characters" (fun () ->
    for c in 0 .. 65535 do
        let legal = c >= 32 && not ("\"*/:<>?\\|".Contains(char c))
        match NtFileNames.parse (units [| 97; c; 97 |]) with
        | Ok path when legal -> equal "part" [| units [| 97; c; 97 |] |] path.Parts
        | Ok _ -> if c <> 58 && c <> 92 then failwithf "accepted U+%04X" c
        | Error _ -> if legal then failwithf "rejected U+%04X" c)

// ---------------------------------------------------------------------------
// Extended attributes
// ---------------------------------------------------------------------------

type Entry = { Name: string; Value: byte[]; Flags: byte }

let ea name (value: string) = { Name = name; Value = Encoding.ASCII.GetBytes value; Flags = 0uy }
let need entry = { entry with Flags = 0x80uy }
let remove name = ea name ""

/// An independent encoder of the documented layout.
let pack (entries: Entry list) : byte[] =
    let last = entries.Length - 1
    entries
    |> List.mapi (fun i e ->
        let body =
            Array.concat [ [| e.Flags; byte e.Name.Length |]; BitConverter.GetBytes(uint16 e.Value.Length)
                           Encoding.Latin1.GetBytes e.Name; [| 0uy |]; e.Value ]
        let size = 4 + body.Length
        let padded = if i = last then size else (size + 3) / 4 * 4
        Array.concat [ BitConverter.GetBytes(if i = last then 0 else padded); body
                       Array.zeroCreate (padded - size) ])
    |> Array.concat

let merged name (expected: Entry list) current patch =
    match NtFileNames.mergeEa current patch with
    | Ok actual -> equal name (pack expected) actual
    | Error status -> failwithf "%s: status %08X" name status

let failed name status current patch =
    match NtFileNames.mergeEa current patch with
    | Ok _ -> failwithf "%s: accepted" name
    | Error actual -> equal name status actual

run "ea merge" (fun () ->
    let old = pack [ ea "A" "1"; need (ea "B" "22"); ea "C" "333" ]
    let before = Array.copy old
    merged "nothing" [] [||] [||]
    merged "create" [ ea "A" "1" ] [||] (pack [ ea "a" "1" ])
    merged "no change" [ ea "A" "1"; need (ea "B" "22"); ea "C" "333" ] old [||]
    merged "add" [ ea "A" "1"; need (ea "B" "22"); ea "C" "333"; ea "D" "4" ] old (pack [ ea "D" "4" ])
    merged "replace" [ ea "A" "1"; ea "C" "333"; ea "B" "new" ] old (pack [ ea "b" "new" ])
    merged "remove" [ ea "A" "1"; ea "C" "333" ] old (pack [ remove "b" ])
    merged "remove last" [ ea "A" "1"; need (ea "B" "22") ] old (pack [ remove "C" ])
    merged "remove all" [] old (pack [ remove "a"; remove "b"; remove "c" ])
    merged "remove absent" [ ea "A" "1"; need (ea "B" "22"); ea "C" "333" ] old (pack [ remove "X" ])
    merged "later wins" [ ea "X" "2" ] [||] (pack [ ea "x" "1"; ea "X" "2" ])
    merged "set then remove" [] [||] (pack [ ea "x" "1"; remove "X" ])
    merged "remove then set" [ ea "X" "1" ] [||] (pack [ remove "x"; ea "X" "1" ])
    merged "prefix is distinct" [ ea "AB" "1"; ea "A" "2" ] (pack [ ea "AB" "1" ]) (pack [ ea "A" "2" ])
    equal "current unchanged" before old)

run "ea is canonical" (fun () ->
    // The first entry is 13 bytes and three of padding.
    let padded = pack [ ea "abc" "1"; ea "c" "2" ]
    for i in 13 .. 15 do padded.[i] <- 0xEEuy
    merged "padding cleared" [ ea "ABC" "1"; ea "C" "2" ] [||] padded
    merged "tail dropped" [ ea "C" "2" ] [||] (Array.append (pack [ ea "c" "2" ]) [| 9uy; 9uy; 9uy |])
    match NtFileNames.mergeEa [||] padded with
    | Ok once -> merged "idempotent" [ ea "ABC" "1"; ea "C" "2" ] once padded
    | Error status -> failwithf "status %08X" status)

run "ea names and flags" (fun () ->
    for c in 0 .. 255 do
        let legal = c >= 32 && c < 128 && not ("\"*+,/:;<=>?[\\]|".Contains(char c))
        let name = "A" + string (char c)
        if legal then merged name [ ea (name.ToUpperInvariant()) "v" ] [||] (pack [ ea name "v" ])
        else failed name invalidEaName [||] (pack [ ea name "v" ])
    failed "empty name" invalidEaName [||] (pack [ ea "" "v" ])
    merged "254" [ ea (String('A', 254)) "v" ] [||] (pack [ ea (String('A', 254)) "v" ])
    failed "255" invalidEaName [||] (pack [ ea (String('A', 255)) "v" ])
    failed "bad removal" invalidEaName [||] (pack [ remove "a*" ])
    for flags in 1 .. 255 do
        if flags <> 0x80 then
            failed "flags" invalidEaName [||] (pack [ { ea "A" "v" with Flags = byte flags } ]))

run "malformed ea lists" (fun () ->
    let good = pack [ ea "AB" "12"; ea "C" "3" ]   // 16 bytes, then 11
    let bad name (data: byte[]) =
        failed name listInconsistent [||] data
        failed (name + ", stored") eaCorrupt data [||]
        equal (name + ", needsEa") true (NtFileNames.needsEa data)
    for length in 1 .. good.Length - 1 do bad (sprintf "%d bytes" length) (Array.truncate length good)
    let patched at (value: byte) =
        let data = Array.copy good
        data.[at] <- value
        data
    for next in 1 .. 255 do
        if next <> 16 then bad (sprintf "next %d" next) (patched 0 (byte next))
    bad "negative next" (patched 3 0x80uy)
    bad "huge next" (patched 2 1uy)
    bad "next at end" (patched 16 12uy)
    bad "no terminator" (patched 10 1uy)
    bad "long value" (patched 23 0xFFuy)
    bad "long name" (patched 21 0xFFuy)
    failed "stored name" eaCorrupt (pack [ ea "*" "v" ]) [||]
    failed "stored flags" eaCorrupt (pack [ { ea "A" "v" with Flags = 1uy } ]) [||]
    failed "structure before names" listInconsistent [||]
        (Array.truncate 14 (pack [ ea "*" "v"; ea "A" "v" ])))

run "ea size limit" (fun () ->
    let sized name size = { ea name "" with Value = Array.create size 7uy }
    // One entry is 8 + 1 + 1 bytes and its value.
    merged "65535" [ sized "A" 65525 ] [||] (pack [ sized "A" 65525 ])
    failed "65536" eaTooLarge [||] (pack [ sized "A" 65526 ])
    let old = pack [ sized "A" 32001 ]              // 32011 bytes, 32012 padded
    merged "sum 65535" [ sized "A" 32001; sized "B" 33513 ] old (pack [ sized "B" 33513 ])
    failed "sum 65536, by padding" eaTooLarge old (pack [ sized "B" 33514 ])
    merged "replacement frees space" [ sized "A" 65525 ] old (pack [ sized "a" 65525 ])
    failed "oversized stored" eaCorrupt (pack [ sized "A" 65526 ]) [||])

run "needsEa" (fun () ->
    let needs entries = NtFileNames.needsEa (pack entries)
    equal "empty" false (NtFileNames.needsEa [||])
    equal "none" false (needs [ ea "A" "\128"; ea "B" "2" ])
    equal "first" true (needs [ need (ea "A" "1"); ea "B" "2" ])
    equal "last" true (needs [ ea "A" "1"; need (ea "B" "2") ])
    match NtFileNames.mergeEa (pack [ need (ea "A" "1") ]) (pack [ ea "A" "1" ]) with
    | Ok data -> equal "replacement clears it" false (NtFileNames.needsEa data)
    | Error status -> failwithf "status %08X" status)

run "ea merges match a model" (fun () ->
    let random = Random 1
    let mutable model : Entry list = []
    let mutable stored : byte[] = [||]
    for _ in 1 .. 3000 do
        let patch =
            List.init (random.Next 6) (fun _ ->
                { Name = String.init (1 + random.Next 2) (fun _ -> string "aAbBcC".[random.Next 6])
                  Value = Array.init (random.Next 6) (fun _ -> byte (random.Next 256))
                  Flags = if random.Next 4 = 0 then 0x80uy else 0uy })
        for e in patch do
            let name = e.Name.ToUpperInvariant()
            model <- List.filter (fun x -> x.Name <> name) model
            if e.Value.Length > 0 then model <- model @ [ { e with Name = name } ]
        merged "step" model stored (pack patch)
        stored <- pack model
        equal "need" (List.exists (fun e -> e.Flags <> 0uy) model) (NtFileNames.needsEa stored))

run "random input is handled" (fun () ->
    let random = Random 2
    let good = pack [ ea "AB" "12"; need (ea "C" "3"); ea "DEF" "45" ]
    for _ in 1 .. 50000 do
        let data = Array.copy good
        for _ in 0 .. random.Next 3 do data.[random.Next data.Length] <- byte (random.Next 256)
        NtFileNames.needsEa data |> ignore
        match NtFileNames.mergeEa [||] data with
        | Ok list ->
            match NtFileNames.mergeEa list [||] with
            | Ok again -> equal "stable" list again
            | Error status -> failwithf "own output refused: %08X" status
        | Error status ->
            if status <> invalidEaName && status <> listInconsistent then failwithf "status %08X" status)

printfn "ALL PASS"
