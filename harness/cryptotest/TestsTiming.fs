/// Timing smoke test (dudect-style): for each routine, interleave calls with a
/// fixed secret (class A) and random secrets (class B), and compare the
/// timing distributions with Welch's t-test on cropped samples. A constant-time
/// routine stays near |t| = 0; a data-dependent branch or table lookup on the
/// secret usually shows |t| in the tens to hundreds. This is a smoke test:
/// noise can give false positives, so the gate threshold is generous.
module CryptoTest.TestsTiming

open System
open System.Diagnostics
open CryptoTest.Native
open CryptoTest.Tests

let welch (a: float[]) (b: float[]) =
    let mean (x: float[]) = Array.average x
    let var (x: float[]) m = (x |> Array.sumBy (fun v -> (v - m) * (v - m))) / float (x.Length - 1)
    let ma, mb = mean a, mean b
    let va, vb = var a ma, var b mb
    (ma - mb) / sqrt (va / float a.Length + vb / float b.Length)

/// samples: setup (class) -> writes the secret into the buffers; run -> one timed call
let measure (n: int) (reps: int) (setup: bool -> unit) (run: unit -> unit) =
    let ta = Collections.Generic.List<float>()
    let tb = Collections.Generic.List<float>()
    let r = Random(7)
    setup true
    for _ in 1 .. 20 do run ()
    for _ in 1 .. n do
        let cls = r.Next 2 = 0
        setup cls
        let t0 = Stopwatch.GetTimestamp()
        for _ in 1 .. reps do run ()
        let dt = float (Stopwatch.GetTimestamp() - t0)
        (if cls then ta else tb).Add dt
    // crop the slowest 10% of each class (interrupts, migrations)
    let crop (l: Collections.Generic.List<float>) =
        let s = l.ToArray() |> Array.sort
        s.[0 .. (s.Length * 9 / 10) - 1]
    welch (crop ta) (crop tb)

let testTiming () =
    let limit = 20.0
    let t (name: string) (n: int) (reps: int) (bufs: Buf list) (setup: bool -> unit) (run: unit -> unit) =
        eprintfn "start %s" name
        let v = measure n reps setup run
        printfn "timing %-40s |t| = %6.2f" name (abs v)
        Console.Out.Flush()
        record "Timing (dudect smoke)" (sprintf "|t| < %.0f" limit) name (abs v < limit) (fun () -> sprintf "|t| = %.1f" v)
        for b in bufs do (b :> IDisposable).Dispose()
    let buf n = new Buf(n, 0)
    let rnd (b: Buf) = b.Write(randBytes b.Len)
    /// same work for both classes (random bytes generated either way), so the
    /// setup itself can't bias the timed call through cache/allocator state
    let secret (b: Buf) (fixedCls: bool) =
        let r = randBytes b.Len
        if fixedCls then Array.Clear r
        b.Write r
    // ct_eq: equal vs differing at byte 0
    let a1, a2 = buf 64, buf 64
    t "ct_eq 64B (equal vs diff)" 4000 50 [ a1; a2 ]
        (fun c -> let d = randBytes 64 in a1.Write d; (if c then a2.Write d else (d.[0] <- d.[0] ^^^ 1uy; a2.Write d)))
        (fun () -> call "crypto_ct_eq" [ a1.Ptr; a2.Ptr; 64L ] |> ignore)
    // soft AES: key schedule + 4 blocks, zero key vs random key
    let ctx, k, pin, pout = buf 1472, buf 16, buf 64, buf 64
    rnd pin
    t "aes soft init+ecb (zero vs rand key)" 2000 1 [ ctx; k; pin; pout ]
        (fun c -> secret k c)
        (fun () -> call "crypto_aes_init" [ ctx.Ptr; k.Ptr; 16L; 0L ] |> ignore
                   call "crypto_aes_ecb_encrypt" [ ctx.Ptr; pin.Ptr; pout.Ptr; 4L; 0L ] |> ignore)
    // soft GHASH via GCM with AES-NI only (feat 1: no PCLMUL), zero H key vs random
    let ctx2, k2, iv, d, o, tg = buf 1472, buf 16, buf 12, buf 256, buf 256, buf 16
    rnd d; rnd iv
    t "gcm soft ghash (zero vs rand key)" 2000 1 [ ctx2; k2; iv; d; o; tg ]
        (fun c -> secret k2 c; call "crypto_aes_init" [ ctx2.Ptr; k2.Ptr; 16L; 1L ] |> ignore)
        (fun () -> call "crypto_aes_gcm_encrypt" [ ctx2.Ptr; iv.Ptr; 12L; d.Ptr; 0L; d.Ptr; o.Ptr; 256L; tg.Ptr; 16L; 1L ] |> ignore)
    // Poly1305: zero key vs random key
    let pk, pm, pt = buf 32, buf 256, buf 16
    rnd pm
    t "poly1305 (zero vs rand key)" 3000 5 [ pk; pm; pt ]
        (fun c -> secret pk c)
        (fun () -> call "crypto_poly1305" [ pt.Ptr; pk.Ptr; pm.Ptr; 256L ] |> ignore)
    // X25519: low-weight scalar vs random
    let xs, xu, xo = buf 32, buf 32, buf 32
    rnd xu
    t "x25519 (scalar 1 vs rand)" 600 1 [ xs; xu; xo ]
        (fun c -> secret xs c; if c then xs.WriteAt(0, [| 1uy |]))
        (fun () -> call "crypto_x25519" [ xo.Ptr; xs.Ptr; xu.Ptr ] |> ignore)
    // P-256: scalar 1 vs random
    let ps, po = buf 32, buf 64
    t "p256 base mul (scalar 1 vs rand)" 400 1 [ ps; po ]
        (fun c -> secret ps c; if c then ps.WriteAt(31, [| 1uy |]))
        (fun () -> call "crypto_p256_base_mul" [ po.Ptr; ps.Ptr ] |> ignore)
    // Ed25519 sign: all-zero key vs random
    let es, em, eo = buf 32, buf 64, buf 64
    rnd em
    t "ed25519 sign (zero vs rand key)" 300 1 [ es; em; eo ]
        (fun c -> secret es c)
        (fun () -> call "crypto_ed25519_sign" [ eo.Ptr; es.Ptr; em.Ptr; 64L; 0L ] |> ignore)
    // HMAC-SHA256 soft: key zero vs random
    let hk, hm, ho = buf 32, buf 64, buf 32
    rnd hm
    t "hmac-sha256 soft (zero vs rand key)" 3000 5 [ hk; hm; ho ]
        (fun c -> secret hk c)
        (fun () -> call "crypto_hmac" [ 3L; ho.Ptr; hk.Ptr; 32L; hm.Ptr; 64L; 0L ] |> ignore)
