#!/usr/bin/env bash
set -euo pipefail
smss=$1
(cd "$smss" && sha256sum -c --quiet - <<'EOF'
ebfecc61a4a4a8621dfaf762c85ebc65d802db9b28b563501de3a538741ea61c  smss.c
d19c92dddac5a0fbfa9542d46154ba47c067625eb4257246bd21852e2dc42e15  sminit.c
EOF
)
# Keep the native entry point and process creation routines. The hosted System
# owns machine initialization; SMSS reports startup failures without a hard error.
sed -f - "$smss/smss.c" > smss.c.new <<'SED'
24,25d
460i\
{\
    UNICODE_STRING ReadyName = RTL_CONSTANT_STRING(L"\\\\RbtSessionReady");\
    OBJECT_ATTRIBUTES Attributes;\
    HANDLE CsrProcess, ReadyEvent;\
    LARGE_INTEGER Poll;\
    PROCESS_BASIC_INFORMATION ProcessInfo;\
    NTSTATUS Status;\
\
    UNREFERENCED_PARAMETER(argc);\
    UNREFERENCED_PARAMETER(argv);\
    UNREFERENCED_PARAMETER(envp);\
    SmpDebug = DebugFlag != 0;\
\
    Status = SmpInit(NULL, &CsrProcess);\
    if (!NT_SUCCESS(Status))\
    {\
        DbgPrint("RBT SMSS: SmpInit failed: %08lx\\n", Status);\
        return Status;\
    }\
\
    InitializeObjectAttributes(&Attributes, &ReadyName, OBJ_CASE_INSENSITIVE, NULL, NULL);\
    Status = NtOpenEvent(&ReadyEvent, EVENT_MODIFY_STATE, &Attributes);\
    if (!NT_SUCCESS(Status))\
    {\
        DbgPrint("RBT SMSS: NtOpenEvent(RbtSessionReady) failed: %08lx\\n", Status);\
        return Status;\
    }\
\
    /* SmpInit checked both directions of the registration; also check that\
     * its actual process is still alive immediately before publishing it. */\
    Poll.QuadPart = 0;\
    Status = NtWaitForSingleObject(CsrProcess, FALSE, &Poll);\
    if (Status != STATUS_TIMEOUT)\
    {\
        NtClose(ReadyEvent);\
        DbgPrint("RBT SMSS: CSRSS not live after registration: wait %08lx\\n", Status);\
        return Status == STATUS_WAIT_0 ? STATUS_PROCESS_IS_TERMINATING : Status;\
    }\
\
    Status = NtSetEvent(ReadyEvent, NULL);\
    NtClose(ReadyEvent);\
    if (!NT_SUCCESS(Status))\
    {\
        DbgPrint("RBT SMSS: NtSetEvent(RbtSessionReady) failed: %08lx\\n", Status);\
        return Status;\
    }\
\
    DbgPrint("RBT SMSS: session 0 CSRSS registered, pid %p\\n", SmpWindowsSubSysProcessId);\
    if (argc == 2 && !strcmp(argv[1], "desktop"))\
    {\
        UNICODE_STRING Command = RTL_CONSTANT_STRING(L"C:\\\\ReactOS\\\\System32\\\\rbtlogon.exe");\
        HANDLE Client;\
        Status = SmpExecuteInitialCommand(0, &Command, &Client, NULL);\
        DbgPrint("SMSS: initial command status %08lx\\n", Status);\
        if (!NT_SUCCESS(Status)) return Status;\
        NtClose(Client);\
    }\
    Status = NtWaitForSingleObject(CsrProcess, FALSE, NULL);\
    if (Status != STATUS_WAIT_0)\
    {\
        DbgPrint("RBT SMSS: waiting for CSRSS failed: %08lx\\n", Status);\
        return Status;\
    }\
\
    Status = NtQueryInformationProcess(CsrProcess, ProcessBasicInformation,\
                                       &ProcessInfo, sizeof(ProcessInfo), NULL);\
    if (!NT_SUCCESS(Status))\
    {\
        DbgPrint("RBT SMSS: querying CSRSS exit failed: %08lx\\n", Status);\
        return Status;\
    }\
\
    DbgPrint("RBT SMSS: CSRSS exited: %08lx\\n", ProcessInfo.ExitStatus);\
    return NT_SUCCESS(ProcessInfo.ExitStatus) ? STATUS_PROCESS_IS_TERMINATING : ProcessInfo.ExitStatus;\
}
460,603d
SED
# Keep the original heap, subsystem/session bookkeeping, secured port and
# dispatch threads. Replace boot policy with one native subsystem launch.
sed -f - "$smss/sminit.c" > sminit.c.new <<'SED'
2476i\
    PRTL_USER_PROCESS_PARAMETERS Parameters = NtCurrentPeb()->ProcessParameters;\
    UNICODE_STRING Image = RTL_CONSTANT_STRING(L"\\\\SystemRoot\\\\System32\\\\csrss.exe");\
    UNICODE_STRING Directory = RTL_CONSTANT_STRING(L"C:\\\\ReactOS\\\\");\
    UNICODE_STRING Command = RTL_CONSTANT_STRING(\
        L"C:\\\\ReactOS\\\\System32\\\\csrss.exe ObjectDirectory=\\\\Windows "\
        L"SharedSection=1024,12288,512 Windows=On SubSystemType=Windows ServerDll=basesrv,1 "\
        L"ServerDll=winsrv:UserServerDllInitialization,3 "\
        L"ServerDll=winsrv:ConServerDllInitialization,2 ProfileControl=Off MaxRequestThreads=16");\
    UNICODE_STRING PortName, SessionsName = RTL_CONSTANT_STRING(L"\\\\Sessions");\
    HANDLE PortHandle, ProcessId = NULL;\
    PSMP_SUBSYSTEM Subsystem;\
    OBJECT_ATTRIBUTES ObjectAttributes;\
    ULONG HardErrorMode;\
    NTSTATUS Status;\
\
    UNREFERENCED_PARAMETER(InitialCommand);\
    SmpDefaultEnvironment = Parameters->Environment;\
    SmpDefaultLibPath = Parameters->DllPath;
2476,2480d
2514c\
        DbgPrint("RBT SMSS: SmpCreateSecurityDescriptors failed: %08lx\\n", Status);
2523a\
    RtlInitUnicodeString(&SmpDebugKeyword, L"debug");\
    RtlInitUnicodeString(&SmpASyncKeyword, L"async");\
    RtlInitUnicodeString(&SmpAutoChkKeyword, L"autocheck");\
    InitializeListHead(&SmpSetupExecuteList);\
    InitializeListHead(&SmpSubSystemList);\
    InitializeListHead(&SmpSubSystemsToLoad);\
    InitializeListHead(&SmpSubSystemsToDefer);\
    InitializeListHead(&SmpExecuteList);\
\
    InitializeObjectAttributes(&ObjectAttributes, &SessionsName,\
                               OBJ_CASE_INSENSITIVE | OBJ_OPENIF | OBJ_PERMANENT,\
                               NULL, SmpPrimarySecurityDescriptor);\
    Status = NtCreateDirectoryObject(&SmpSessionsObjectDirectory,\
                                     DIRECTORY_ALL_ACCESS, &ObjectAttributes);\
    if (!NT_SUCCESS(Status))\
    {\
        DbgPrint("RBT SMSS: NtCreateDirectoryObject(Sessions) failed: %08lx\\n", Status);\
        return Status;\
    }\

2532c\
    if (!NT_SUCCESS(Status))\
    {\
        DbgPrint("RBT SMSS: NtCreatePort(SmApiPort) failed: %08lx\\n", Status);\
        return Status;\
    }
2546c\
    if (!NT_SUCCESS(Status))\
    {\
        DbgPrint("RBT SMSS: creating first SM API thread failed: %08lx\\n", Status);\
        return Status;\
    }
2557c\
    if (!NT_SUCCESS(Status))\
    {\
        DbgPrint("RBT SMSS: creating second SM API thread failed: %08lx\\n", Status);\
        return Status;\
    }
2559i\
    Status = SmpLoadSubSystem(&Image, &Directory, &Command, 0, &ProcessId, 0);\
    if (!NT_SUCCESS(Status))\
    {\
        DbgPrint("RBT SMSS: SmpLoadSubSystem(csrss.exe) failed: %08lx\\n", Status);\
        return Status;\
    }\
\
    /* SM may signal its internal event even if connecting back to SB failed. */\
    Subsystem = SmpLocateKnownSubSysByType(0, IMAGE_SUBSYSTEM_WINDOWS_GUI);\
    if (!Subsystem)\
    {\
        DbgPrint("RBT SMSS: no Windows subsystem registered in session 0\\n");\
        return STATUS_PORT_NOT_SET;\
    }\
\
    if (!Subsystem->PortHandle || !Subsystem->SbApiPort || !Subsystem->ProcessHandle ||\
        Subsystem->ProcessHandle != SmpWindowsSubSysProcess ||\
        Subsystem->ClientId.UniqueProcess != ProcessId)\
    {\
        DbgPrint("RBT SMSS: incomplete CSRSS registration for pid %p\\n", ProcessId);\
        SmpDereferenceSubsystem(Subsystem);\
        return STATUS_PORT_DISCONNECTED;\
    }\
\
    *ProcessHandle = Subsystem->ProcessHandle;\
    SmpDereferenceSubsystem(Subsystem);\
    return STATUS_SUCCESS;
2559,2590d
SED
