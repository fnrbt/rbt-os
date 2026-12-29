module AppState

open AppCanvas
open CapRpc

// One opaque object per application. The tag names both the codec and
// its version; an empty editor document is still an eight-byte object.
let private tag index =
    match index with
    | 0 -> 0x31474D49 // IMG1
    | 1 -> 0x31464450 // PDF1
    | 2 -> 0x31434F44 // DOC1
    | _ -> 0x3154494C // LIT1

let private limit index = if index = 2 then documentBytes else 65536

let private report index message =
    putS message; putd index; nl ()

let close value =
    match value with
    | Bytes b -> bufFrozenRelease b
    | Image image -> boxRelease image
    | Remote _ | Capability _ -> release value |> ignore
    | _ -> ()

let private text p size =
    let mutable i = 0
    let mutable ok = true
    while ok && i < size do
        let c = kRd8 p (i * 1<bytes>)
        ok <- c = 10 || (c >= 32 && c <= 126)
        i <- i + 1
    if ok then Some (strFromBytes p (size * 1<bytes>)) else None

let private decode index grant consume =
    let n = bufFrozenLength grant
    if n < stateHeaderBytes || n > limit index then false
    else
        // Copy once: no writable pointer into a frozen grant may escape,
        // and a per-byte frozen read would take the IPC lock for every byte.
        let h = bufAllocPrivate (n * 1<bytes>)
        if h = 0 then false
        else
            let p = bufAddrPtr h
            let size = n - stateHeaderBytes
            let body = kAdd p (stateHeaderBytes * 1<bytes>)
            let ok =
                bufFrozenCopyOut grant 0<bytes> p (n * 1<bytes>) &&
                kRd32 p 0<bytes> = tag index && kRd32 p 4<bytes> = size &&
                consume { Size = size
                          Word = fun offset -> kRd32 body (offset * 1<bytes>)
                          Text = fun () -> text body size }
            bufRelease h
            ok

// A missing object may be created. An unknown codec or failed read must
// not let the first autosave overwrite the user's previous document.
let private load index target id permitWrite consume =
    match invoke target id (Word 0L) with
    | Bytes grant ->
        let ok = decode index grant consume
        bufFrozenRelease grant
        if ok then permitWrite ()
        report index (if ok then "[APPS] restored " else "[APPS] invalid state ")
        ok
    | Error code when code = unknown -> permitWrite (); false
    | other -> close other; report index "[APPS] FAIL read "; false

let private encode index target id size produce =
    if size < 0 || size > limit index - stateHeaderBytes then false
    else
        let n = size + stateHeaderBytes
        let h = bufAllocPrivate (n * 1<bytes>)
        if h = 0 then false
        else
            let p = bufAddrPtr h
            kWr32 p 0<bytes> (tag index)
            kWr32 p 4<bytes> size
            let body = kAdd p (stateHeaderBytes * 1<bytes>)
            produce { Word = fun offset v -> kWr32 body (offset * 1<bytes>) v
                      Text = fun offset s -> strCopyBytes s (kAdd body (offset * 1<bytes>)) (s.Length * 1<bytes>) |> ignore }
            let grant = bufFreeze h
            if grant = noFrozenBuf then bufRelease h; false
            else
                let reply = invoke target id (Bytes grant)
                bufFrozenRelease grant
                match reply with
                | Word written -> written = int64 n
                | other -> close other; false

let private save index target id size produce =
    let ok = encode index target id size produce
    report index (if ok then "[APPS] saved " else "[APPS] FAIL save ")
    ok

// Resolve and discover methods once, not on every keypress. Only the
// returned object is kept for the lifetime of this window.
let attach (app: App) index root =
    let name = if index = 2 then "document" else "storage"
    let target = byName root "resolve" (Text name)
    match target with
    | Error code when index = 2 && code = denied ->
        report index "[APPS] document denied "
        Empty
    | _ ->
        match lookup target "read", lookup target "write" with
        | Some r, Some w when r.Input = wordKind && r.Output = bytesKind && w.Input = bytesKind && w.Output = wordKind ->
            let mutable writable = false
            let read consume =
                writable <- false
                load index target r.Id (fun () -> writable <- true) consume
            app.Attach { Load = read; Save = fun size produce -> writable && save index target w.Id size produce }
            target
        | _ -> close target; report index "[APPS] FAIL storage "; Empty
