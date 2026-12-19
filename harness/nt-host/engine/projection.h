#pragma once
BOOLEAN RbtBack(PCONTROL_AREA area);
VOID RbtRelease(PCONTROL_AREA area);
VOID RbtUnproject(PCONTROL_AREA area, PVOID va);
VOID RbtCommit(PCONTROL_AREA area, PMMPTE first, SIZE_T pages);
NTSTATUS RbtProject(PCONTROL_AREA area, PVOID va, SIZE_T start, SIZE_T pages, ULONG protection);
