/* sxsprobe.exe: side-by-side Common Controls through ReactOS's own activation
 * contexts, without a CRT. sxs_probe.sh embeds three manifests as resources 31,
 * 32 and 33. Each only requests Common Controls, 5.82, 6.0 or 7.0; the assemblies
 * themselves must be deployed on the guest's volume.
 *
 * 7.0 must always be refused. For each of the others, the class and DLL lookups,
 * the assembly's description, NTDLL's path redirection and the loader must all
 * agree on the one deployed assembly. Exit codes:
 *   0  "[SXS] PASS": both assemblies passed every check
 *   1  "[SXS] FAIL": the first wrong result, including only one assembly missing
 *   2  "[SXS] MISSING": neither assembly is deployed */
#include <windows.h>
#include <winternl.h>

#ifndef ERROR_SXS_CANT_GEN_ACTCTX
#define ERROR_SXS_CANT_GEN_ACTCTX 14001L
#endif

__declspec(dllimport) ULONG __cdecl DbgPrint(const char *format, ...);
__declspec(dllimport) NTSTATUS NTAPI RtlDosApplyFileIsolationRedirection_Ustr(
    ULONG flags, PUNICODE_STRING name, PUNICODE_STRING extension, PUNICODE_STRING static_string,
    PUNICODE_STRING dynamic_string, PUNICODE_STRING *new_name, PULONG new_flags,
    PSIZE_T file_name_size, PSIZE_T required_length);

enum { EXIT_PASS, EXIT_FAIL, EXIT_MISSING };

/* ReactOS's window class data. Offsets and lengths are in bytes, and the lengths
 * exclude terminators. The strings lie in the section but outside this record. */
typedef struct ClassData {
    ULONG size;
    ULONG reserved;
    ULONG name_length;
    ULONG name_offset; /* From this record. */
    ULONG module_length;
    ULONG module_offset; /* From the section's base. */
} ClassData;
_Static_assert(sizeof(ClassData) == 24, "ReactOS class redirection layout");

typedef struct Control {
    WORD resource;
    const char *request;
    const char *passed;
    PCWSTR class_name;
    PCWSTR identity;
    PCWSTR directory;
    PCWSTR manifest;
    PCWSTR dll;
} Control;

#define DIRECTORY(version) \
    L"amd64_microsoft.windows.common-controls_6595b64144ccf1df_" version L"_none_deadbeef"
#define CONTROL(resource, request, version, class_name) { \
        resource, request, "[SXS] " version " " class_name " comctl32.dll policy=none\n", L"" class_name, \
        L"Microsoft.Windows.Common-Controls,processorArchitecture=\"amd64\"," \
        L"publicKeyToken=\"6595b64144ccf1df\",type=\"win32\",version=\"" version L"\"", \
        DIRECTORY(version), \
        L"C:\\ReactOS\\WinSxS\\Manifests\\" DIRECTORY(version) L".manifest", \
        L"C:\\ReactOS\\WinSxS\\" DIRECTORY(version) L"\\comctl32.dll" }

static const Control v5 = CONTROL(31, "5.82", "5.82.2600.2982", "SysListView32");
static const Control v6 = CONTROL(32, "6.0", "6.0.2600.2982", "6.0.2600.2982!SysListView32");

static const char *subject = "startup"; /* The request being checked. */

static __declspec(noreturn) void fail(const char *stage, ULONG error)
{
    DbgPrint("[SXS] FAIL %s: %s, error=%lu (0x%08lx)\n", subject, stage, error, error);
    ExitProcess(EXIT_FAIL);
}

static WCHAR lower(WCHAR c)
{
    return c >= L'A' && c <= L'Z' ? (WCHAR)(c + (L'a' - L'A')) : c;
}

/* The whole counted string must match. Only ASCII is ever expected. */
static BOOL matches(const UNICODE_STRING *actual, PCWSTR expected, BOOL ignore_case)
{
    ULONG count = actual->Length / sizeof(WCHAR), i;
    for (i = 0; i < count && expected[i]; i++) {
        WCHAR a = actual->Buffer[i], b = expected[i];
        if (ignore_case ? lower(a) != lower(b) : a != b) return FALSE;
    }
    return i == count && !expected[i];
}

static void expect(const char *stage, UNICODE_STRING actual, PCWSTR expected, BOOL ignore_case)
{
    if (matches(&actual, expected, ignore_case)) return;
    /* The line must fit DbgPrint's 512 bytes. */
    if (actual.Length > 300 * sizeof(WCHAR)) actual.Length = 300 * sizeof(WCHAR);
    DbgPrint("[SXS] FAIL %s: %s is \"%wZ\"\n", subject, stage, &actual);
    ExitProcess(EXIT_FAIL);
}

static BOOL contains(const void *base, SIZE_T size, const void *data, SIZE_T length)
{
    ULONG_PTR offset = (ULONG_PTR)data - (ULONG_PTR)base;
    return base && data && (ULONG_PTR)data >= (ULONG_PTR)base && offset <= size && length <= size - offset;
}

/* A string of length bytes, which must lie within the size bytes at base. */
static UNICODE_STRING string_in(const char *stage, const void *base, SIZE_T size, const void *text, ULONG length)
{
    UNICODE_STRING string;
    if (!length || length % sizeof(WCHAR) || length > 0xfffe || (ULONG_PTR)text % sizeof(WCHAR) ||
        !contains(base, size, text, length))
        fail(stage, ERROR_INVALID_DATA);
    string.Length = string.MaximumLength = (USHORT)length;
    string.Buffer = (PWSTR)text;
    return string;
}

/* Returns INVALID_HANDLE_VALUE only if the assembly could not be found. */
static HANDLE create_context(HMODULE self, WORD resource)
{
    static ACTCTXW request = {
        .cbSize = sizeof(request),
        .dwFlags = ACTCTX_FLAG_RESOURCE_NAME_VALID | ACTCTX_FLAG_HMODULE_VALID,
    };
    HANDLE context;
    request.lpResourceName = MAKEINTRESOURCEW(resource);
    request.hModule = self;
    SetLastError(ERROR_SUCCESS);
    context = CreateActCtxW(&request);
    if (context == INVALID_HANDLE_VALUE) {
        ULONG error = GetLastError();
        if (error != ERROR_SXS_CANT_GEN_ACTCTX) fail("CreateActCtxW", error);
    } else if (!context) {
        fail("CreateActCtxW returned NULL", GetLastError());
    }
    return context;
}

/* Look name up in the active context, which must be the one that answers. The
 * caller's own reference to it keeps the result valid. */
static void find(const char *stage, HANDLE context, ULONG section, PCWSTR name, ACTCTX_SECTION_KEYED_DATA *data)
{
    data->cbSize = sizeof(*data);
    data->lpData = data->lpSectionBase = NULL;
    data->ulLength = data->ulSectionTotalLength = 0;
    data->hActCtx = NULL;
    data->ulAssemblyRosterIndex = 0;
    if (!FindActCtxSectionStringW(FIND_ACTCTX_SECTION_KEY_RETURN_HACTCTX, NULL, section, name, data))
        fail(stage, GetLastError());
    if (data->hActCtx) ReleaseActCtx(data->hActCtx);
    if (data->hActCtx != context) fail("lookup answered by another context", ERROR_INVALID_HANDLE);
    if (!data->ulLength || !contains(data->lpSectionBase, data->ulSectionTotalLength, data->lpData, data->ulLength))
        fail(stage, ERROR_INVALID_DATA);
}

/* Returns the roster index of the assembly that has both the DLL and the class. */
static ULONG check_sections(const Control *control, HANDLE context)
{
    static ACTCTX_SECTION_KEYED_DATA dll, class;
    const ClassData *data;
    find("DLL redirection", context, ACTIVATION_CONTEXT_SECTION_DLL_REDIRECTION, L"comctl32.dll", &dll);
    find("class redirection", context, ACTIVATION_CONTEXT_SECTION_WINDOW_CLASS_REDIRECTION, L"SysListView32", &class);
    if (!dll.ulAssemblyRosterIndex || dll.ulAssemblyRosterIndex != class.ulAssemblyRosterIndex)
        fail("DLL and class are not from one assembly", ERROR_INVALID_DATA);

    data = class.lpData;
    if (class.ulLength < sizeof(*data) || data->size < sizeof(*data)) fail("class data size", class.ulLength);
    expect("class name",
           string_in("class name range", class.lpSectionBase, class.ulSectionTotalLength,
                     (const BYTE *)data + data->name_offset, data->name_length),
           control->class_name, FALSE);
    expect("class module",
           string_in("class module range", class.lpSectionBase, class.ulSectionTotalLength,
                     (const BYTE *)class.lpSectionBase + data->module_offset, data->module_length),
           L"comctl32.dll", TRUE);
    return dll.ulAssemblyRosterIndex;
}

static void check_assembly(const Control *control, HANDLE context, ULONG roster)
{
    static union {
        ACTIVATION_CONTEXT_ASSEMBLY_DETAILED_INFORMATION info;
        BYTE bytes[4096];
    } buffer;
    const ACTIVATION_CONTEXT_ASSEMBLY_DETAILED_INFORMATION *info = &buffer.info;
    UNICODE_STRING manifest;
    SIZE_T size = 0;
    if (!QueryActCtxW(0, context, &roster, AssemblyDetailedInformationInActivationContext,
                      &buffer, sizeof(buffer), &size))
        fail("QueryActCtxW", GetLastError());
    if (size < sizeof(*info) || size > sizeof(buffer)) fail("assembly information size", (ULONG)size);

    expect("assembly identity",
           string_in("assembly identity range", &buffer, size, info->lpAssemblyEncodedAssemblyIdentity,
                     info->ulEncodedAssemblyIdentityLength),
           control->identity, FALSE);
    expect("assembly directory",
           string_in("assembly directory range", &buffer, size, info->lpAssemblyDirectoryName,
                     info->ulAssemblyDirectoryNameLength),
           control->directory, TRUE);

    manifest = string_in("manifest path range", &buffer, size, info->lpAssemblyManifestPath,
                         info->ulManifestPathLength);
    if (manifest.Length >= 4 * sizeof(WCHAR)) {
        UNICODE_STRING prefix = manifest;
        prefix.Length = 4 * sizeof(WCHAR);
        if (matches(&prefix, L"\\??\\", FALSE)) {
            manifest.Buffer += 4;
            manifest.Length -= 4 * sizeof(WCHAR);
        }
    }
    expect("manifest path", manifest, control->manifest, TRUE);

    if (info->ulPolicyPathType != ACTIVATION_CONTEXT_PATH_TYPE_NONE || info->ulPolicyPathLength ||
        info->lpAssemblyPolicyPath)
        fail("unexpected publisher policy, path type", info->ulPolicyPathType);
}

/* The path NTDLL redirects the name to, and the one the loader really uses. */
static void check_paths(const Control *control)
{
    static WCHAR name[] = L"comctl32.dll", path[MAX_PATH];
    UNICODE_STRING input, output, *selected = NULL;
    HMODULE module;
    NTSTATUS status;
    ULONG length;

    input.Length = sizeof(name) - sizeof(WCHAR);
    input.MaximumLength = sizeof(name);
    input.Buffer = name;
    output.Length = 0;
    output.MaximumLength = sizeof(path);
    output.Buffer = path;
    status = RtlDosApplyFileIsolationRedirection_Ustr(0, &input, NULL, &output, NULL, &selected, NULL, NULL, NULL);
    if (status < 0) fail("RtlDosApplyFileIsolationRedirection_Ustr", (ULONG)status);
    if (selected != &output) fail("redirection did not select the static string", ERROR_INVALID_DATA);
    expect("redirected path", string_in("redirected path range", path, sizeof(path), output.Buffer, output.Length),
           control->dll, TRUE);

    module = LoadLibraryW(name);
    if (!module) fail("LoadLibraryW", GetLastError());
    length = GetModuleFileNameW(module, path, MAX_PATH);
    if (!length || length >= MAX_PATH) fail("GetModuleFileNameW", GetLastError());
    expect("loaded path", string_in("loaded path range", path, sizeof(path), path, length * sizeof(WCHAR)),
           control->dll, TRUE);
    if (!FreeLibrary(module)) fail("FreeLibrary", GetLastError());
}

/* Consumes the caller's reference to context. */
static void check_control(const Control *control, HANDLE context)
{
    ULONG_PTR cookie = 0;
    subject = control->request;
    if (!ActivateActCtx(context, &cookie)) fail("ActivateActCtx", GetLastError());
    check_assembly(control, context, check_sections(control, context));
    check_paths(control);
    if (!DeactivateActCtx(0, cookie)) fail("DeactivateActCtx", GetLastError());
    ReleaseActCtx(context);
    DbgPrint("%s", control->passed);
}

__declspec(noreturn) void WINAPI SxsProbeEntry(void)
{
    HMODULE self;
    HANDLE context5, context6;
    DbgPrint("[SXS] BEGIN\n");
    self = GetModuleHandleW(NULL);
    if (!self) fail("GetModuleHandleW", GetLastError());

    subject = "7.0";
    if (create_context(self, 33) != INVALID_HANDLE_VALUE) fail("unsupported version was accepted", ERROR_SUCCESS);
    DbgPrint("[SXS] 7.0 rejected 14001\n");

    /* Try both before judging either: only a complete absence is the baseline. */
    subject = v5.request;
    context5 = create_context(self, v5.resource);
    subject = v6.request;
    context6 = create_context(self, v6.resource);
    if (context5 == INVALID_HANDLE_VALUE && context6 == INVALID_HANDLE_VALUE) {
        DbgPrint("[SXS] %s missing 14001\n", v5.request);
        DbgPrint("[SXS] %s missing 14001\n", v6.request);
        DbgPrint("[SXS] MISSING\n");
        ExitProcess(EXIT_MISSING);
    }
    if (context5 == INVALID_HANDLE_VALUE || context6 == INVALID_HANDLE_VALUE) {
        subject = context5 == INVALID_HANDLE_VALUE ? v5.request : v6.request;
        fail("only this assembly is missing", ERROR_SXS_CANT_GEN_ACTCTX);
    }

    check_control(&v5, context5);
    check_control(&v6, context6);
    DbgPrint("[SXS] PASS\n");
    ExitProcess(EXIT_PASS);
}
