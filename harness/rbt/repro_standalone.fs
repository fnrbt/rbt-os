module ReproStandalone

// Specialization names enter the GC table and must be stable across processes.
let rec buildList n (element: 'a) acc =
    if n = 0L then acc
    else buildList (n - 1L) element (element :: acc)

let main () =
    buildList 100000L 3L [] |> List.fold (fun a x -> a + x) 0L
