// Track WF: exercise the real lib/crypto/crypto.fs KPtr wrappers in a booted RBT kernel.
module CryptoKMain

let private writeString (dst: KPtr) (text: string) =
    for i in 0 .. text.Length - 1 do
        kWr8 dst (i * 1<bytes>) (int text.[i])

let private report (label: string) (value: int) =
    putS label
    putd value
    nl ()

let main () : int64 =
    uartInit ()
    rtMemoryInit (pageInit ())
    let key = kScratch 128<bytes>
    if key = kptrNull then kernelPanic "crypto KPtr test: no scratch memory"
    let msg = kAdd key 8<bytes>
    let typed = kAdd key 40<bytes>
    let raw = kAdd key 72<bytes>
    writeString key "Jefe"
    writeString msg "what do ya want for nothing?"
    let feat = cryptoCpuFeatures ()
    report "A " (cryptoHmacK CRYPTO_SHA256 typed key 4<bytes> msg 28<bytes> feat)
    report "B " ((kRd8 typed 0<bytes> <<< 24) ||| (kRd8 typed 1<bytes> <<< 16) ||| (kRd8 typed 2<bytes> <<< 8) ||| kRd8 typed 3<bytes>)
    report "C " (kRd8 typed 31<bytes>)
    report "D " (cryptoHmac CRYPTO_SHA256 (kRaw raw) (kRaw key) 4 (kRaw msg) 28 feat)
    report "E " (cryptoCtEqK typed raw 32<bytes>)
    kWr8 raw 5<bytes> (kRd8 raw 5<bytes> ^^^ 1)
    report "F " (cryptoCtEqK typed raw 32<bytes>)
    kWr32 raw 0<bytes> 0
    kWr32 raw 4<bytes> 0
    report "G " (cryptoRandFillK raw 8<bytes> 0)
    report "H " (if kRd32 raw 0<bytes> <> 0 || kRd32 raw 4<bytes> <> 0 then 1 else 0)
    ioWr32 (ioPortOf 0xf4) 0<regoff> 0 // QEMU isa-debug-exit (host status 1)
    0L
