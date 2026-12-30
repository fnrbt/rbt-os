module PosixLeaves

open System.Runtime.InteropServices

[<EnvironmentRuntime.CompilerIntrinsic("sysv:rbtx_musl_memcpy")>]
let private nativeMemcpy (dst: int64) (src: int64) (count: uint64) : int64 = failwith "intrinsic"

[<EnvironmentRuntime.CompilerIntrinsic("sysv:rbtx_musl_memmove")>]
let private nativeMemmove (dst: int64) (src: int64) (count: uint64) : int64 = failwith "intrinsic"

[<EnvironmentRuntime.CompilerIntrinsic("sysv:rbtx_musl_memcmp")>]
let private nativeMemcmp (left: int64) (right: int64) (count: uint64) : int = failwith "intrinsic"

[<EnvironmentRuntime.CompilerIntrinsic("sysv:rbtx_musl_memset")>]
let private nativeMemset (dst: int64) (value: int) (count: uint64) : int64 = failwith "intrinsic"

[<EnvironmentRuntime.CompilerIntrinsic("sysv:rbtx_musl_strlen")>]
let private nativeStrlen (text: int64) : uint64 = failwith "intrinsic"

[<UnmanagedCallersOnly(EntryPoint = "rbt_posix_memcpy")>]
let memcpy (dst: int64) (src: int64) (count: uint64) : int64 = nativeMemcpy dst src count

[<UnmanagedCallersOnly(EntryPoint = "rbt_posix_memmove")>]
let memmove (dst: int64) (src: int64) (count: uint64) : int64 = nativeMemmove dst src count

[<UnmanagedCallersOnly(EntryPoint = "rbt_posix_memcmp")>]
let memcmp (left: int64) (right: int64) (count: uint64) : int = nativeMemcmp left right count

[<UnmanagedCallersOnly(EntryPoint = "rbt_posix_memset")>]
let memset (dst: int64) (value: int) (count: uint64) : int64 = nativeMemset dst value count

[<UnmanagedCallersOnly(EntryPoint = "rbt_posix_strlen")>]
let strlen (text: int64) : uint64 = nativeStrlen text
