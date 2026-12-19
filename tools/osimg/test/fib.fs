namespace OsImgTest
// Fixture source for scripts/test_osimg.sh. fib.rbo.b64 = base64 of
//   rbtc -o fib.rbo --entry main fib.fs
// built by rbt-compiler branch fsc-os at 0ffa9144 (RBTAOTM1 v2). Regenerate when the
// format or the entry convention changes. Expected COM1 line: "rbt: fib 6765".
type CompilerIntrinsicAttribute(name: string) =
    inherit System.Attribute()

[<AutoOpen>]
module Hello =
    [<CompilerIntrinsic("port_out8")>]
    let portOut8 (port: int) (v: int) : unit = ()
    [<CompilerIntrinsic("port_in8")>]
    let portIn8 (port: int) : int = 0

    let putc (c: char) =
        while portIn8 0x3FD &&& 0x20 = 0 do ()
        portOut8 0x3F8 (int c)

    let rec putDec (n: int) =
        if n >= 10 then putDec (n / 10)
        putc (char (48 + n % 10))

    let fib n =
        let mutable a = 0
        let mutable b = 1
        for _ in 1 .. n do
            let t = a + b
            a <- b
            b <- t
        a

    let main () : int =
        putc 'r'; putc 'b'; putc 't'; putc ':'; putc ' '; putc 'f'; putc 'i'; putc 'b'; putc ' '
        putDec (fib 20)
        putc '\n'
        42
