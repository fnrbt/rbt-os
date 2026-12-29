module Environment

open Wire

// IDs name a contract, not an endpoint; knowing one conveys no authority.
// Role 1 v1 rights 1 is Work. Role 2 v1 rights 1 is a delegated scheduling
// domain, not hardware. Other roles start at 16. Providers enforce rights.
type Role = { Id: int; Version: int; Rights: int }

// Initial grants, then Ready. Later grants and withdrawals use the same
// connection. A Grant without an attached endpoint pair does not decode.
[<Protocol>]
type Bootstrap =
    | [<WireId(1)>] Grant of role: Role * port: Channel<unit>
    | [<WireId(2)>] Ready
    | [<WireId(3)>] Withdraw of role: Role

// Run 41 answers Done 42; Quiesce answers Stopped.
[<Protocol>]
type Work =
    | [<WireId(1)>] Run of value: int
    | [<WireId(2)>] Done of value: int
    | [<WireId(3)>] Quiesce
    | [<WireId(4)>] Stopped
