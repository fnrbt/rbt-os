[<AutoOpen>]
module GpuVirtio

// Capsets are not ordered. Venus uses capset version zero, unlike VirGL.
// Keep GET_CAPSET inside the dedicated 4 KiB response page.
let vgpuCapsetVersion features id maxVersion size =
    if features &&& 1 = 0 || maxVersion < 0 || size <= 0 || size > 4096 - 24 then -1
    elif id = 1 && maxVersion >= 1 then 1
    elif id = 2 && maxVersion >= 1 && features &&& 16 <> 0 then min 2 maxVersion
    elif id = 4 && features &&& 24 = 24 && size >= 20 then 0
    else -1

// Venus wire format 1: vkSetReplyCommandStreamMESA followed by
// vkEnumerateInstanceVersion with GENERATE_REPLY. Simple pointers and
// size_t are 64-bit on the wire, with no alignment padding between fields.
let vgpuVenusVersionWords resource =
    [| 178; 0; 1; 0; resource; 0; 0; 4096; 0
       137; 1; 1; 0 |]

let vgpuVenusReply command result presentLo presentHi version =
    if command = 137 && result = 0 && presentLo = 1 && presentHi = 0 &&
       version >= 0x400000 && version < 0x20000000 then version
    else 0
