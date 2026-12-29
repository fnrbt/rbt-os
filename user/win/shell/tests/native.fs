/// ShellActivation.fs as Home's compiler sees it: rbtc --run ../ShellActivation.fs native.fs
/// ActivationTests.fsx is the real test. Returns 0, or the number of the first failed check.
module ShellActivationNative

open ShellActivation

let private ask (p: Provider) (text: string) =
    let request = Array.zeroCreate<byte> maxTarget
    for i = 0 to text.Length - 1 do request.[i] <- byte (int text.[i])
    activate p request text.Length

let main () : int =
    let p = create ()
    let mutable runs = 0
    let run () =
        runs <- runs + 1
        runs < 4
    let app = bind p "rbt-app:org.gimp.GIMP" (LaunchApp run)
    let document = bind p "C:\\Documents\\My notes.txt" (OpenDocument run)
    let web = bind p "https://example.com/a" (OpenWeb run)
    match app with
    | None -> 1
    | Some grant ->
        if Option.isNone document || Option.isNone web then 2
        elif Option.isSome (bind p "https://example.com/../a" (OpenWeb run)) then 3
        elif Option.isSome (bind p "rbt-app:b" (OpenWeb run)) then 4
        elif not (ask p "rbt-app:org.gimp.GIMP" && ask p "C:\\Documents\\My notes.txt" && ask p "https://example.com/a") then 5
        elif ask p "https://example.com/a" then 6 // The fourth run reports failure.
        elif ask p "https://example.com/b" || runs <> 4 then 7
        else
            revoke grant
            if ask p "rbt-app:org.gimp.GIMP" || runs <> 4 then 8
            else
                shut p
                if ask p "https://example.com/a" || runs <> 4 then 9 else 0
