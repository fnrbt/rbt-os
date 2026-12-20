open System.IO
open Js.CryptoBackend

let exports =
    [ for name, _, _ in Crypto.routines do
          if name.StartsWith("crypto_", System.StringComparison.Ordinal) then yield name
      for name, _ in Crypto.aliases do yield name ]

// linkAll fixes up relative calls and aligns each routine. Keep the blob intact;
// ELF function symbols point directly at its public entries, with no trampolines.
let code, offsets = Crypto.linkAll exports
File.WriteAllBytes("crypto.bin", code)

let emit () =
    use asm = File.CreateText("crypto.s")
    asm.WriteLine(".text\n.p2align 6\n.Lblob:\n.incbin \"crypto.bin\"")
    for name in exports do
        let bytes, _ = Crypto.assembleCached name
        fprintfn asm ".globl %s\n.type %s, @function" name name
        fprintfn asm ".set %s, .Lblob + %d\n.size %s, %d" name offsets[name] name bytes.Length

emit ()
