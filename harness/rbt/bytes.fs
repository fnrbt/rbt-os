let main (_: int) =
    let code = [| 0x50uy; 0x80uy; 0xffuy; 0uy |]
    let ok = code.Length = 4 && int code.[0] = 80 && int code.[1] = 128 && int code.[2] = 255 && int code.[3] = 0
    code.[1] <- 0x48uy
    if ok && int code.[1] = 72 then 0 else 1
