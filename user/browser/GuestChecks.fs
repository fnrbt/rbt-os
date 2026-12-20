module GuestChecks

open GuestJs

let private tile image startsRight =
    match load image (if startsRight then 1 else 0) with
    | None -> 10
    | Some page ->
        let keys = [| 0; 97; 32; 82; 115; 32; 115 |]
        SceneChecks.checkWith startsRight (fun display i persist present ->
            let right = startsRight <> (i = 2 || i >= 5)
            let key = keys.[i]
            (i = 0 || input page key (key = 82)) && side page = (if right then 1 else 0) &&
            BrowserPaint.draw display (draw page) persist present)

// A different source program, not a precomputed key->frame map. Each instance
// captures its own counter; keyup reads the state written on keydown.
let private independent image =
    match load image 0, load image 0 with
    | Some a, Some b ->
        let key p c expected = input p c (c = 75) && side p = expected
        if not (key a 32 0 && key a 75 0 && key b 75 0 && key a 75 1 && key b 82 0 && key a 97 1 && key b 75 1 && key a 120 0) then 11
        elif side b <> 1 then 12
        else 42
    | _ -> 13

let check image variant =
    let left = tile image false
    if left <> 42 then left
    else
        let right = tile image true
        if right <> 42 then right else independent variant
