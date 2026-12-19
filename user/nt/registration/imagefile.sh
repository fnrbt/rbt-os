#!/usr/bin/env bash
set -euo pipefail

src=$1/ntoskrnl/io/iomgr/file.c
out=$2/imagefile-iop.c

# IopQueryNameInternal handles both Ob/audit and DOS-device name queries.
# The bound files have no DeviceObject to query, and no DOS path.
sed -n '1940,1969p' "$src" | sha256sum | grep -q '^1de2a9733723eb25b1f90ad643927db1d6edfcd1bcff57a58926c8bb5b39c7f4 '
sed '1940i\
extern NTSTATUS NTAPI RbtQueryImageFileName(PFILE_OBJECT, BOOLEAN,\
                                           POBJECT_NAME_INFORMATION, ULONG, PULONG);\

     1962i\
    if (!FileObject->DeviceObject)\
    {\
        Status = RbtQueryImageFileName(FileObject, QueryDosName, ObjectNameInfo,\
                                       Length, ReturnLength);\
        if (Status != STATUS_NOT_SUPPORTED) return Status;\
    }\
' "$src" > "$out.new"
if cmp -s "$out.new" "$out"; then
    rm -- "$out.new"
else
    mv -- "$out.new" "$out"
fi
