let main (_: int) =
    // Test 2: List processing - sorting, filtering, mapping
    let rec build n acc = if n = 0 then acc else build (n - 1) (n :: acc)
    
    // Insertion sort on a list
    let rec insert x lst =
        match lst with
        | [] -> [x]
        | h :: t ->
            if x <= h then x :: lst
            else h :: insert x t
    
    let rec insertionSort lst =
        match lst with
        | [] -> []
        | h :: t -> insert h (insertionSort t)
    
    // Build a list in reverse order to get an unsorted list
    let xs = [5; 3; 8; 1; 9; 2; 7; 4; 6; 10]
    let sorted = insertionSort xs
    
    // Print list elements
    let rec printList lst =
        match lst with
        | [] -> ()
        | h :: t ->
            printfn "%d" h
            printList t
    
    printfn "sorted:"
    printList sorted
    
    // Filter evens
    let evens = List.filter (fun x -> x % 2 = 0) sorted
    printfn "evens:"
    printList evens
    
    // Map: square each
    let squared = List.map (fun x -> x * x) sorted
    printfn "squared:"
    printList squared
    
    // Sum
    let total = List.fold (fun a x -> a + x) 0 sorted
    printfn "sum = %d" total
    
    // Length
    printfn "length = %d" (List.length sorted)
    if sorted = [1;2;3;4;5;6;7;8;9;10] && evens = [2;4;6;8;10] && squared = [1;4;9;16;25;36;49;64;81;100] && total = 55 && List.length sorted = 10 then 0 else 1
