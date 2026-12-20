#pragma once

BOOLEAN NTAPI RbtStartDocuments(VOID);
NTSTATUS RbtSaveDocuments(VOID);
BOOLEAN RbtDocumentSize(PFILE_OBJECT file, PULONG length);
NTSTATUS RbtReadDocument(PFILE_OBJECT file, PVOID buffer, ULONG length, PIO_STATUS_BLOCK iosb);
