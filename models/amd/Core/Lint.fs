/// Hardware lint: flags driver programming that real Raven hardware would
/// reject, and anything this model does not understand (an unmodelled
/// register, an unsupported packet, a doorbell nobody owns), so that a
/// "passing" Linux run cannot hide a gap in the model.  Each (rule, key) is
/// reported once, as
///     [fakeamd] HWLINT <rule>: <detail>          (fails the verdict)
///     [fakeamd] HWLINT <rule>: <detail> [info]   (advisory)
namespace FakeAmd

open System.Collections.Generic

type Lint(log: string -> unit) =
    let seen = HashSet<string>()
    let mutable count = 0
    let mutable infos = 0
    member _.Count = count
    member _.Infos = infos
    member _.Report(rule: string, key: string, detail: string) =
        if seen.Add(rule + "@" + key) then
            count <- count + 1
            log ("HWLINT " + rule + ": " + detail)
    member _.Info(rule: string, key: string, detail: string) =
        if seen.Add(rule + "@" + key) then
            infos <- infos + 1
            log ("HWLINT " + rule + ": " + detail + " [info]")
    member _.Reset() = seen.Clear()
