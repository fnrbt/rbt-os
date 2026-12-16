[<AutoOpen>]
module RcAttrs

// Module-level state markers for the rbt switch (docs/handoff/RC.md 9.3; track RC, set RC.8).
// fsc ignores them. rbt's front end reads them by name when it checks what each heap-entry root
// (spawn closure, AP entry, native-entry closure) can reach:
//   [<PerProc>]    a module-level F# heap value (array, record, closure) that each heap gets its own
//                  private copy of. Use for state written and read under one proc only.
//   [<Immutable>]  a module-level F# heap value filled by its initialiser (or by kernel init before
//                  any proc starts) and never written afterwards; copied as a constant.
//   [<HeapEntry>]  on a parameter: a closure passed here starts running on another heap (spawn,
//                  AP entry, native entry). rbt checks what it reaches.
// Shared mutable tables get none of these: they become raw memory with typed views (RC.md 9.1, 9.3).

type PerProcAttribute() =
    inherit System.Attribute()

type ImmutableAttribute() =
    inherit System.Attribute()

type HeapEntryAttribute() =
    inherit System.Attribute()

/// [<NoAllocArg>] on a function-typed parameter (rt.fs isrFsharp, fsharpEntry1/2): the argument
/// must be a lambda or a [<NoAlloc>] function; rbt checks it transitively (fsc ignores it).
[<System.AttributeUsage(System.AttributeTargets.Parameter)>]
type NoAllocArgAttribute() =
    inherit System.Attribute()
