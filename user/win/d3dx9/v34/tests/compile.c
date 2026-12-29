// Compare D3DXCompileShader of this project's d3dx9_34 with that of Wine's builtin one, on synthetic HLSL.
// Wine's DLL is a static import; ours is rbt_d3dx9_34.dll beside this program. No device is needed.
//
// The compilers have different versions, so their bytecode is not compared byte by byte. The shaders of both
// must have the same expected meaning instead: version, arithmetic, the constant it reads, and the layout of
// that constant. Wine's D3DXDisassembleShader and D3DXGetShaderConstantTable read the shaders of both.
// Which register a compiler chooses is up to it, but its code and both constant tables must agree on that.
//
// Of diagnostics, only a word that names the problem is expected, not their wording, length or final NUL.
// Not called: a null shader output, which is not optional, and which Wine may dereference.
//
// Exits with 0 if all is as expected, 1 if not, or 2 if either is not the DLL it should be.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <d3dx9.h>
#include <stdio.h>
#include <string.h>

#define COUNT(array) (sizeof(array) / sizeof *(array))

typedef __typeof__(&D3DXCompileShader) CompileShader;
typedef __typeof__(&D3DXDisassembleShader) DisassembleShader;
typedef __typeof__(&D3DXGetShaderConstantTable) GetTable;

// The import table's entry. The plain name may be a thunk in this program.
extern CompileShader __imp_D3DXCompileShader;

enum { Wine, Ours, Providers };
static const char *const names[Providers] = {"wine", "ours"};
static CompileShader compileShader[Providers];
static DisassembleShader wineDisassemble;
static GetTable wineGetTable;

// --- provenance, as in wine.c ---------------------------------------------------------

static int refuse(const char *reason)
{
    printf("provenance: %s (error %lu)\n", reason, GetLastError());
    return 2;
}

// Wine marks its own DLLs after the DOS header.
static BOOL isBuiltin(HMODULE module)
{
    static const char mark[] = "Wine builtin DLL";
    return !memcmp((const char *)module + sizeof(IMAGE_DOS_HEADER), mark, sizeof mark);
}

// The export `name` of `module`, or null if it is missing or some other module's code
static void *exported(HMODULE module, const char *name)
{
    HMODULE owner = NULL;
    void *const address = (void *)GetProcAddress(module, name);
    const DWORD flags = GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT;
    if (!address || !GetModuleHandleExA(flags, address, &owner) || owner != module) return NULL;
    return address;
}

static int findProviders(void)
{
    static const char file[] = "rbt_d3dx9_34.dll";
    char path[MAX_PATH + sizeof file];
    HMODULE modules[Providers];

    modules[Wine] = GetModuleHandleA("d3dx9_34.dll");
    if (!modules[Wine]) return refuse("d3dx9_34.dll is not loaded");
    if (!isBuiltin(modules[Wine])) return refuse("d3dx9_34.dll is not Wine's builtin");

    // Name the directory, so that nothing is searched for.
    const DWORD length = GetModuleFileNameA(NULL, path, MAX_PATH);
    char *const slash = length && length < MAX_PATH ? strrchr(path, '\\') : NULL;
    if (!slash) return refuse("no path of this program");
    strcpy(slash + 1, file);
    modules[Ours] = LoadLibraryA(path);
    if (!modules[Ours]) return refuse("cannot load rbt_d3dx9_34.dll");
    if (modules[Ours] == modules[Wine]) return refuse("both providers are one module");
    if (isBuiltin(modules[Ours])) return refuse("rbt_d3dx9_34.dll is a Wine builtin");

    for (int i = 0; i < Providers; ++i) {
        compileShader[i] = (CompileShader)exported(modules[i], "D3DXCompileShader");
        if (!compileShader[i]) {
            printf("%s: ", names[i]);
            return refuse("D3DXCompileShader is missing or forwarded");
        }
        if (!GetModuleFileNameA(modules[i], path, MAX_PATH)) return refuse("a module has no path");
        printf("%s: %s at %p\n", names[i], path, (void *)modules[i]);
    }
    wineDisassemble = (DisassembleShader)exported(modules[Wine], "D3DXDisassembleShader");
    wineGetTable = (GetTable)exported(modules[Wine], "D3DXGetShaderConstantTable");
    if (!wineDisassemble || !wineGetTable) return refuse("an export of wine is missing or forwarded");
    if (compileShader[Wine] != __imp_D3DXCompileShader)
        return refuse("the static import is not d3dx9_34.dll's export");
    return 0;
}

// --- includes ---------------------------------------------------------------------------

// Follows every source, outside of the length that is passed
#define GARBAGE "\n#error read past the given length\n@ } {"

// Each file includes the next one, and the shader the first.
static const struct { const char *name; D3DXINCLUDE_TYPE type; const char *text; } files[] = {
    {"outer.hlsl", D3DXINC_LOCAL, "#include <middle.hlsl>\nfloat4 tint;\n" GARBAGE},
    {"middle.hlsl", D3DXINC_SYSTEM, "#include \"leaf.hlsl\"\n#define SHADE(a, b) ((a) PLUS (b))\n" GARBAGE},
    {"leaf.hlsl", D3DXINC_LOCAL, "#define PLUS +\n" GARBAGE}
};

struct Includer {
    ID3DXInclude iface; // first, so that a pointer to it is one to the Includer
    UINT available;     // how many of `files` can be opened
    UINT depth, opens, closes, misuses;
    BOOL topHasParent;
};

static HRESULT WINAPI openInclude(ID3DXInclude *iface, D3DXINCLUDE_TYPE type, const char *name, const void *parent,
                                  const void **data, UINT *bytes)
{
    struct Includer *const this = (struct Includer *)iface;
    const UINT i = this->depth;
    if (i >= COUNT(files) || type != files[i].type || strcmp(name, files[i].name) ||
        (i && parent != files[i - 1].text)) {
        printf("  unexpected Open of %s, type %d, parent %p, at depth %u\n", name, (int)type, parent, i);
        ++this->misuses;
        return E_FAIL;
    }
    if (!i) this->topHasParent = parent != NULL;
    if (i >= this->available) return E_FAIL;
    *data = files[i].text;
    *bytes = (UINT)(strlen(files[i].text) - strlen(GARBAGE));
    ++this->depth;
    ++this->opens;
    return S_OK;
}

// The file opened last must be closed first.
static HRESULT WINAPI closeInclude(ID3DXInclude *iface, const void *data)
{
    struct Includer *const this = (struct Includer *)iface;
    if (!this->depth || data != files[this->depth - 1].text) {
        printf("  unexpected Close of %p at depth %u\n", data, this->depth);
        ++this->misuses;
        return E_FAIL;
    }
    --this->depth;
    ++this->closes;
    return S_OK;
}

static ID3DXIncludeVtbl includeMethods = {openInclude, closeInclude};

// --- cases ------------------------------------------------------------------------------

// Compiling `main` instead of `shade` would leave neither arithmetic nor a constant.
static const char arithmetic[] =
    "float4 tint;\n"
    "float4 main(float4 v : SEMANTIC) : SEMANTIC { return v; }\n"
    "float4 shade(float4 v : SEMANTIC) : SEMANTIC { return v OP tint; }\n";
static const char including[] =
    "#include \"outer.hlsl\"\n"
    "float4 shade(float4 v : COLOR) : COLOR { return SHADE(v, tint); }\n";
static const char malformed[] = "float4 shade(float4 v : COLOR) : COLOR { return v + ; }\n";
// Only valid if OPTIONAL is defined as nothing
static const char optional[] =
    "OPTIONAL float4 tint;\n"
    "float4 shade(float4 v : COLOR) : COLOR { return v * tint; }\n";

#define DEFINES(semantic, op) (const D3DXMACRO[]){{"SEMANTIC", semantic}, {"OP", op}, {NULL, NULL}}

enum Operation { Multiply, Add, Operations };
static const char *const mnemonics[Operations] = {"mul ", "add "};

enum { NoHandler = -1 };

static const struct Case {
    const char *name, *source;
    const D3DXMACRO *defines;
    int available; // files that the include handler can open, or NoHandler
    const char *entry, *profile;
    HRESULT result;
    // If it succeeds:
    DWORD version;
    enum Operation operation;
    // If it fails, what the messages must contain, or null if there must be none:
    const char *diagnostic;
    BOOL onlyOurs; // Wine's compiler is not called.
} cases[] = {
#define VALID(name, source, defines, available, profile, version, operation) \
    {name, source, defines, available, "shade", profile, D3D_OK, version, operation, NULL, FALSE}
#define BOTH(semantic, profile, version) \
    VALID("multiply", arithmetic, DEFINES(semantic, "*"), NoHandler, profile, version, Multiply), \
    VALID("add", arithmetic, DEFINES(semantic, "+"), NoHandler, profile, version, Add)
#define INVALID(name, source, available, entry, profile, result, diagnostic) \
    {name, source, DEFINES("COLOR", "*"), available, entry, profile, result, 0, Multiply, diagnostic, FALSE}
    BOTH("POSITION", "vs_2_0", D3DVS_VERSION(2, 0)),
    BOTH("POSITION", "vs_3_0", D3DVS_VERSION(3, 0)),
    BOTH("COLOR", "ps_2_0", D3DPS_VERSION(2, 0)),
    BOTH("COLOR", "ps_3_0", D3DPS_VERSION(3, 0)),
    VALID("nested includes", including, NULL, COUNT(files), "ps_3_0", D3DPS_VERSION(3, 0), Add),
    // A null definition is an empty one. The vkd3d-shader 1.10 of Wine 9 cannot be relied on for that.
    {"macro with a null definition", optional, (const D3DXMACRO[]){{"OPTIONAL", NULL}, {NULL, NULL}}, NoHandler,
     "shade", "ps_3_0", D3D_OK, D3DPS_VERSION(3, 0), Multiply, NULL, TRUE},
    INVALID("include without a handler", including, NoHandler, "shade", "ps_3_0", E_FAIL, "outer.hlsl"),
    INVALID("nested include that cannot be opened", including, 1, "shade", "ps_3_0", E_FAIL, "middle.hlsl"),
    INVALID("malformed source", malformed, NoHandler, "shade", "ps_3_0", E_FAIL, "syntax"),
    INVALID("missing entry point", arithmetic, NoHandler, "absent", "ps_3_0", E_FAIL, "absent"),
    INVALID("unknown profile", arithmetic, NoHandler, "shade", "zz_9_9", E_NOTIMPL, NULL)
};

// --- checks -----------------------------------------------------------------------------

enum { WithMessages = 1, WithTable = 2, OutputChoices = 4 };

static const struct Case *currentCase;
static const char *currentProvider;
static UINT currentOutputs, failures;

static BOOL check(BOOL condition, const char *text, int line)
{
    if (condition) return TRUE;
    ++failures;
    printf("compile.c:%d: %s, %s, %s, messages %s, table %s: failed: %s\n", line, currentCase->name,
           currentCase->profile, currentProvider, currentOutputs & WithMessages ? "given" : "null",
           currentOutputs & WithTable ? "given" : "null", text);
    return FALSE;
}
#define CHECK(condition) check((condition) != 0, #condition, __LINE__)

// What outputs point to before a call. It is only compared.
static void *untouchedObject;
#define UNTOUCHED ((void *)&untouchedObject)

static BOOL isObject(const void *output) { return output && output != UNTOUCHED; }

// Wine's buffers may really be ID3DBlobs. These methods and Release are compatible.
static const char *textOf(ID3DXBuffer *buffer, UINT *size)
{
    *size = buffer->lpVtbl->GetBufferSize(buffer);
    return buffer->lpVtbl->GetBufferPointer(buffer);
}

// The buffer need not end with NUL.
static BOOL contains(ID3DXBuffer *buffer, const char *wanted)
{
    UINT size;
    const char *const text = textOf(buffer, &size);
    const SIZE_T length = strlen(wanted);
    for (SIZE_T i = 0; text && i + length <= size; ++i)
        if (!memcmp(text + i, wanted, length)) return TRUE;
    return FALSE;
}

static BOOL hasVisibleText(ID3DXBuffer *buffer)
{
    UINT size;
    const char *const text = textOf(buffer, &size);
    for (UINT i = 0; text && i < size; ++i)
        if (text[i] > ' ' && text[i] <= '~') return TRUE;
    return FALSE;
}

static void printText(const char *what, ID3DXBuffer *buffer)
{
    UINT size;
    const char *const text = textOf(buffer, &size);
    if (text) printf("  %s: %.*s\n", what, (int)size, text);
}

struct Code {
    UINT count[Operations];
    UINT constantReads, constant; // by these operations and mov, and the float register read last
};

// Walk the tokens of a shader of version 2 or 3. Returns whether they are well-formed up to an END that is the
// last one. Wine's compiler moves the constant to a temporary register first, so the sources of mov count too.
static BOOL walk(const DWORD *tokens, UINT count, struct Code *out)
{
    memset(out, 0, sizeof *out);
    for (UINT at = 1; at < count;) {
        const DWORD token = tokens[at++], opcode = token & D3DSI_OPCODE_MASK;
        if (token == D3DSIO_END) return at == count;
        const UINT length = opcode == D3DSIO_COMMENT ? (token & D3DSI_COMMENTSIZE_MASK) >> D3DSI_COMMENTSIZE_SHIFT
                                                     : (token & D3DSI_INSTLENGTH_MASK) >> D3DSI_INSTLENGTH_SHIFT;
        if (token >> 31 || length > count - at) return FALSE;
        const BOOL move = opcode == D3DSIO_MOV;
        if (move || opcode == D3DSIO_MUL || opcode == D3DSIO_ADD) {
            // A destination and one or two sources, without relative addressing or predicates
            if (length != (move ? 2u : 3u)) return FALSE;
            if (!move) ++out->count[opcode == D3DSIO_MUL ? Multiply : Add];
            for (UINT i = 1; i < length; ++i) { // after the destination
                const DWORD source = tokens[at + i];
                const DWORD type = (source & D3DSP_REGTYPE_MASK) >> D3DSP_REGTYPE_SHIFT |
                                   (source & D3DSP_REGTYPE_MASK2) >> D3DSP_REGTYPE_SHIFT2;
                if (type != D3DSPR_CONST) continue;
                ++out->constantReads;
                out->constant = source & D3DSP_REGNUM_MASK;
            }
        }
        at += length;
    }
    return FALSE;
}

// Check that `tint` is the only constant and a float4 in one register. Returns that register, or -1.
static int checkTable(ID3DXConstantTable *table)
{
    D3DXCONSTANTTABLE_DESC all;
    D3DXCONSTANT_DESC desc;
    UINT count = 1;
    memset(&all, 0, sizeof all);
    memset(&desc, 0, sizeof desc);
    CHECK(table->lpVtbl->GetDesc(table, &all) == D3D_OK);
    CHECK(all.Version == currentCase->version);
    CHECK(all.Constants == 1);
    const D3DXHANDLE tint = table->lpVtbl->GetConstantByName(table, NULL, "tint");
    if (!CHECK(tint != NULL)) return -1;
    if (!CHECK(table->lpVtbl->GetConstantDesc(table, tint, &desc, &count) == D3D_OK)) return -1;
    CHECK(count == 1);
    CHECK(desc.Name && !strcmp(desc.Name, "tint"));
    CHECK(desc.RegisterSet == D3DXRS_FLOAT4 && desc.RegisterCount == 1);
    CHECK(desc.Class == D3DXPC_VECTOR && desc.Type == D3DXPT_FLOAT);
    CHECK(desc.Rows == 1 && desc.Columns == 4 && desc.Elements == 1);
    CHECK(desc.StructMembers == 0 && desc.Bytes == 4 * sizeof(FLOAT));
    return (int)desc.RegisterIndex;
}

// Returns the register of `tint` in the shader's own constant table as Wine reads it, or -1.
static int checkShader(ID3DXBuffer *shader)
{
    const enum Operation wanted = currentCase->operation, other = wanted == Add ? Multiply : Add;
    const DWORD *const tokens = shader->lpVtbl->GetBufferPointer(shader);
    const UINT size = shader->lpVtbl->GetBufferSize(shader);
    struct Code code;
    // Wine trusts the tokens, so go on only if they are well-formed.
    if (!CHECK(tokens && size >= 2 * sizeof *tokens && size % sizeof *tokens == 0)) return -1;
    if (!CHECK(tokens[0] == currentCase->version)) return -1;
    if (!CHECK(walk(tokens, size / sizeof *tokens, &code))) return -1;
    CHECK(code.count[wanted] == 1 && code.count[other] == 0);
    CHECK(code.constantReads == 1);

    ID3DXBuffer *listing = NULL;
    CHECK(wineDisassemble(tokens, FALSE, NULL, &listing) == D3D_OK);
    if (CHECK(listing != NULL)) {
        const UINT before = failures;
        CHECK(contains(listing, currentCase->profile));
        CHECK(contains(listing, mnemonics[wanted]) && !contains(listing, mnemonics[other]));
        if (failures != before) printText("disassembly", listing);
        CHECK(listing->lpVtbl->Release(listing) == 0);
    }

    ID3DXConstantTable *table = NULL;
    int constant = -1;
    CHECK(wineGetTable(tokens, &table) == D3D_OK);
    if (CHECK(table != NULL)) {
        constant = checkTable(table);
        CHECK(constant >= 0 && (UINT)constant == code.constant);
        CHECK(table->lpVtbl->Release(table) == 0);
    }
    return constant;
}

// Returns whether the include handler got a parent for the first file.
static BOOL run(int provider)
{
    const struct Case *const c = currentCase;
    const BOOL valid = c->result == D3D_OK;
    struct Includer includer = {.iface = {&includeMethods}, .available = c->available > 0 ? (UINT)c->available : 0};
    ID3DXBuffer *shader = UNTOUCHED, *messages = UNTOUCHED;
    ID3DXConstantTable *table = UNTOUCHED;
    char source[512];
    const UINT length = (UINT)strlen(c->source);
    if (!CHECK(length + sizeof GARBAGE <= sizeof source)) return FALSE;
    strcpy(source, c->source);
    strcpy(source + length, GARBAGE);

    const HRESULT result = compileShader[provider](source, length, c->defines,
                                                   c->available == NoHandler ? NULL : &includer.iface, c->entry,
                                                   c->profile, 0, &shader, currentOutputs & WithMessages ? &messages : NULL,
                                                   currentOutputs & WithTable ? &table : NULL);
    memset(source, 0xcc, sizeof source); // Nothing may depend on it any more.
    if (!CHECK(result == c->result))
        printf("  result %08lx, expected %08lx\n", (unsigned long)result, (unsigned long)c->result);

    // All files that were opened are closed, also after a failure.
    CHECK(includer.opens == includer.available);
    CHECK(includer.closes == includer.opens && !includer.depth && !includer.misuses);

    if (currentOutputs & WithMessages) {
        CHECK(messages != UNTOUCHED);
        // Success may come with warnings.
        if (!valid) CHECK(isObject(messages) == (c->diagnostic != NULL));
        if (isObject(messages)) {
            if (!valid) CHECK(hasVisibleText(messages));
            const BOOL named = !c->diagnostic || CHECK(contains(messages, c->diagnostic));
            if (result != c->result || !named) printText("messages", messages);
            CHECK(messages->lpVtbl->Release(messages) == 0);
        }
    }

    int constant = -1;
    CHECK(valid ? isObject(shader) : !shader);
    if (isObject(shader)) {
        if (valid) constant = checkShader(shader);
        CHECK(shader->lpVtbl->Release(shader) == 0);
    }
    // The table must outlive the shader.
    CHECK(valid && currentOutputs & WithTable ? isObject(table) : table == UNTOUCHED);
    if (isObject(table)) {
        if (valid) CHECK(checkTable(table) == constant);
        CHECK(table->lpVtbl->Release(table) == 0);
    }
    return includer.topHasParent;
}

int main(void)
{
    // Keep the diagnostics if a provider crashes.
    setvbuf(stdout, NULL, _IONBF, 0);
    const int refused = findProviders();
    if (refused) return refused;

    UINT calls = 0;
    for (UINT i = 0; i < COUNT(cases); ++i) {
        const UINT before = failures;
        currentCase = &cases[i];
        for (currentOutputs = 0; currentOutputs < OutputChoices; ++currentOutputs) {
            BOOL topHasParent[Providers] = {FALSE};
            for (int j = currentCase->onlyOurs ? Ours : Wine; j < Providers; ++j, ++calls) {
                currentProvider = names[j];
                topHasParent[j] = run(j);
            }
            if (currentCase->onlyOurs) continue;
            currentProvider = "both";
            CHECK(topHasParent[Wine] == topHasParent[Ours]);
        }
        printf("%s, %s: %s\n", currentCase->name, currentCase->profile, failures == before ? "ok" : "FAILED");
    }
    printf("%s: %u cases, %u calls, %u failed checks\n", failures ? "FAIL" : "PASS", (UINT)COUNT(cases), calls,
           failures);
    return failures ? 1 : 0;
}
