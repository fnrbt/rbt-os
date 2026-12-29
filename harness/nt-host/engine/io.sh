#!/usr/bin/env bash
set -euo pipefail
src=$1
(cd "$src/.." && sha256sum -c --quiet - <<'EOF'
0282c89b000d9cdd90778de56baf2031a31afd8cf9f312050c9ad6c551b9b010  ntoskrnl/io/iomgr/iomgr.c
b59c52b17047f28fcda69193fb84753621bb31c111206806d2d2964927aac3b1  ntoskrnl/io/iomgr/iofunc.c
5c48cb031922720f1a6ecd4912efb57946c30b8a8667a42c107d7c2d31899f93  drivers/base/null/null.c
EOF
)

# Share the I/O core with the normal boot path, without entering PnP or
# touching the boot volume. The component has no ARC or SystemRoot links.
sed -f - "$src/io/iomgr/iomgr.c" > iomgr.c.new <<'SED'
539i\
static CODE_SEG("INIT") BOOLEAN NTAPI\
IopInitializeCore(IN BOOLEAN InitializePnpNotifications)\
{\
    LARGE_INTEGER ExpireTime;\

539,551d
576s/^    /    if (InitializePnpNotifications) /
611i\
    return TRUE;\
}\
\
CODE_SEG("INIT")\
BOOLEAN\
NTAPI\
RbtInitIo(VOID)\
{\
    extern BOOLEAN NTAPI RbtProveIo(VOID);\
    UNICODE_STRING Name = RTL_CONSTANT_STRING(L"\\\\Device");\
    OBJECT_ATTRIBUTES Attributes;\
    HANDLE Handle;\
    NTSTATUS Status;\
\
    /* ExpCreateSystemRootLink normally creates this directory. */\
    InitializeObjectAttributes(&Attributes, &Name,\
                               OBJ_CASE_INSENSITIVE | OBJ_PERMANENT,\
                               NULL, SePublicDefaultUnrestrictedSd);\
    Status = NtCreateDirectoryObject(&Handle, DIRECTORY_ALL_ACCESS, &Attributes);\
    if (!NT_SUCCESS(Status))\
    {\
        DPRINT1("Failed to create \\\\Device directory: 0x%lx\\n", Status);\
        return FALSE;\
    }\
    NtClose(Handle);\
    return IopInitializeCore(FALSE) && RbtProveIo();\
}\
\
CODE_SEG("INIT")\
BOOLEAN\
NTAPI\
IoInitSystem(IN PLOADER_PARAMETER_BLOCK LoaderBlock)\
{\
    NTSTATUS Status;\
    CHAR Buffer[256];\
    ANSI_STRING NtBootPath, RootString;\
\
    /* Initialize empty NT Boot Path */\
    RtlInitEmptyAnsiString(&NtBootPath, Buffer, sizeof(Buffer));\
\
    if (!IopInitializeCore(TRUE)) return FALSE;\

SED

# Replace only the two unimplemented extended attribute services.
sed -f - "$src/io/iomgr/iofunc.c" > iofunc.c.new <<'SED'
2255,2272c\
#include "ea.inc"
3077,3090d
SED

# Stock Null is linked into the resident kernel image here, so do not ask
# ARM3 to page that image out. Driver dispatch and unload stay upstream.
sed '15s/^/static /;168s/^/static /;170s/DriverEntry/RbtNullDriverEntry/;181,183d' \
    "$src/../drivers/base/null/null.c" > null.inc.new
