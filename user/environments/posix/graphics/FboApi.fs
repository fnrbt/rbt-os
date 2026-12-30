/// GLES2 C ABI for framebuffer objects. Every entry point is a no-op without a current context.
module PosixFboApi

/// Records a framebuffer result; 0 is success.
let private report (state: PosixGlesState.State) (code: int) : unit =
    if code <> 0 then PosixGlesState.error state code

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glGenFramebuffers")>]
let glGenFramebuffers (count: int) (ids: int64) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding -> report binding.State (PosixFbo.genFramebuffers binding.State.Framebuffers count ids)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glBindFramebuffer")>]
let glBindFramebuffer (target: int) (id: int) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding -> report binding.State (PosixFbo.bindFramebuffer binding.State.Framebuffers target id)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glDeleteFramebuffers")>]
let glDeleteFramebuffers (count: int) (ids: int64) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding -> report binding.State (PosixFbo.deleteFramebuffers binding.State.Framebuffers count ids)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glFramebufferTexture2D")>]
let glFramebufferTexture2D (target: int) (attachment: int) (textureTarget: int) (texture: int) (level: int) : unit =
    match PosixEgl.current () with
    | None -> ()
    | Some binding ->
        report binding.State
            (PosixFbo.framebufferTexture2D binding.State.Framebuffers binding.State.Storage target attachment textureTarget texture level)

[<System.Runtime.InteropServices.UnmanagedCallersOnly(EntryPoint="rbt_posix_glCheckFramebufferStatus")>]
let glCheckFramebufferStatus (target: int) : int =
    match PosixEgl.current () with
    | None -> 0
    | Some binding ->
        if target = 0x8D40 then PosixFbo.status binding.State.Framebuffers
        else
            PosixGlesState.error binding.State 0x0500
            0
