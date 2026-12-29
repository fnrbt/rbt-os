// crypt32.dll: the CryptoAPI signatures and Win32 calls around Crypt32.fs.
//
// Only the functions in crypt32.def exist. Whatever an argument asks for that is not provided is
// an error, never something ignored: no option can widen what the process's grant allows.
#define WIN32_LEAN_AND_MEAN
#define CERT_CHAIN_PARA_HAS_EXTRA_FIELDS
#define WINIMPM // This DLL defines the functions that wincrypt.h declares.
#include <stddef.h>
#include <stdint.h>
#include <windows.h>
#include <wincrypt.h>

// Laid out by Crypt32.fs: StateBytes = Page + PageBytes.
static int64_t state[(256 + 4096) / 8];
#define AT(type, field, offset) (offsetof(type, field) == (offset))
_Static_assert(AT(CERT_CONTEXT, pbCertEncoded, 8) && AT(CERT_CONTEXT, cbCertEncoded, 16) &&
               AT(CERT_CONTEXT, pCertInfo, 24) && AT(CERT_CONTEXT, hCertStore, 32) &&
               sizeof(CERT_CONTEXT) <= 112 - 64, "Crypt32.fs context layout");
_Static_assert(AT(CERT_INFO, SerialNumber, 8) && AT(CERT_INFO, SignatureAlgorithm, 24) && AT(CERT_INFO, Issuer, 48) &&
               AT(CERT_INFO, NotBefore, 64) && AT(CERT_INFO, NotAfter, 72) && AT(CERT_INFO, Subject, 80) &&
               AT(CERT_INFO, SubjectPublicKeyInfo, 96) && AT(CERT_INFO, SubjectPublicKeyInfo.PublicKey, 120) &&
               AT(CERT_INFO, IssuerUniqueId, 144) && AT(CERT_INFO, SubjectUniqueId, 168) &&
               AT(CERT_INFO, cExtension, 192) && AT(CERT_INFO, rgExtension, 200) && sizeof(CERT_INFO) == 320 - 112,
               "Crypt32.fs certificate layout");
_Static_assert(AT(CERT_EXTENSION, fCritical, 8) && AT(CERT_EXTENSION, Value, 16) && sizeof(CERT_EXTENSION) == 32 &&
               AT(CRYPT_ALGORITHM_IDENTIFIER, Parameters, 8) && AT(CRYPT_BIT_BLOB, pbData, 8) &&
               AT(CRYPT_BIT_BLOB, cUnusedBits, 16) && AT(CERT_NAME_BLOB, pbData, 8), "Crypt32.fs blob layout");
_Static_assert(AT(CERT_CHAIN_CONTEXT, TrustStatus, 4) && AT(CERT_CHAIN_CONTEXT, cChain, 12) &&
               AT(CERT_CHAIN_CONTEXT, rgpChain, 16) && sizeof(CERT_CHAIN_CONTEXT) == 136 - 64 &&
               AT(CERT_SIMPLE_CHAIN, TrustStatus, 4) && AT(CERT_SIMPLE_CHAIN, cElement, 12) &&
               AT(CERT_SIMPLE_CHAIN, rgpElement, 16) && sizeof(CERT_SIMPLE_CHAIN) == 184 - 144 &&
               AT(CERT_CHAIN_ELEMENT, pCertContext, 8) && AT(CERT_CHAIN_ELEMENT, TrustStatus, 16) &&
               sizeof(CERT_CHAIN_ELEMENT) == 56, "Crypt32.fs chain layout");

static CRITICAL_SECTION lock;

// Crypt32.fs. Each returns a result >= 0 or a negated Win32 error.
int64_t WINAPI RbtCertOpenStore(int64_t *, int64_t roots);
int64_t WINAPI RbtCertDuplicateStore(int64_t *, HCERTSTORE);
int64_t WINAPI RbtCertCloseStore(int64_t *, HCERTSTORE, int64_t check);
int64_t WINAPI RbtCertFind(int64_t *, HCERTSTORE, int64_t type, const void *para, PCCERT_CONTEXT previous);
int64_t WINAPI RbtCertAdd(int64_t *, HCERTSTORE, const BYTE *, int64_t size, int64_t disposition, int64_t want);
int64_t WINAPI RbtCertDelete(int64_t *, PCCERT_CONTEXT);
int64_t WINAPI RbtCertCreateContext(int64_t *, const BYTE *, int64_t size);
int64_t WINAPI RbtCertDuplicateContext(int64_t *, PCCERT_CONTEXT);
int64_t WINAPI RbtCertFreeContext(int64_t *, PCCERT_CONTEXT);
int64_t WINAPI RbtCertSameId(const CERT_INFO *, const CERT_INFO *);
int64_t WINAPI RbtCertSameBlob(const CERT_NAME_BLOB *, const CERT_NAME_BLOB *);
int64_t WINAPI RbtCertGetChain(int64_t *, PCCERT_CONTEXT, HCERTSTORE, int64_t flags, int64_t revocation);
int64_t WINAPI RbtCertDuplicateChain(int64_t *, PCCERT_CHAIN_CONTEXT);
int64_t WINAPI RbtCertFreeChain(int64_t *, PCCERT_CHAIN_CONTEXT);
int64_t WINAPI RbtCertPolicy(int64_t *, PCCERT_CHAIN_CONTEXT, const WCHAR *host, int64_t ignored);
int64_t WINAPI RbtCertTeardown(int64_t *);

// --- imported by Crypt32.fs as win64:NAME --------------------------------------

int64_t WINAPI RbtCertAlloc(int64_t size) { return (intptr_t)HeapAlloc(GetProcessHeap(), HEAP_ZERO_MEMORY, (SIZE_T)size); }
int64_t WINAPI RbtCertRelease(int64_t address) { return HeapFree(GetProcessHeap(), 0, (void *)(intptr_t)address); }

// --- results -------------------------------------------------------------------

static int64_t unlocked(int64_t result)
{
    LeaveCriticalSection(&lock);
    if (result < 0) SetLastError((DWORD)-result);
    return result;
}

#define LOCKED(call) (EnterCriticalSection(&lock), unlocked(call))
static void *pointer(int64_t result) { return result < 0 ? NULL : (void *)(intptr_t)result; }

static BOOL fail(DWORD error)
{
    SetLastError(error);
    return FALSE;
}

static void *none(DWORD error)
{
    SetLastError(error);
    return NULL;
}

// The low word is for certificates, the high word for messages, which do not matter here.
static BOOL isX509(DWORD encoding) { return (encoding & 0xffff) == X509_ASN_ENCODING; }

// --- stores ----------------------------------------------------------------------

static WCHAR upper(WCHAR c) { return c >= 'a' && c <= 'z' ? (WCHAR)(c - 32) : c; }

// The only system store is ROOT, and there is only one: the grant's.
static HCERTSTORE openSystem(const void *name, BOOL wide)
{
    static const char root[] = "ROOT";
    if (!name) return none((DWORD)E_INVALIDARG);
    for (int i = 0; i < (int)sizeof(root); ++i) {
        const WCHAR c = wide ? ((const WCHAR *)name)[i] : (WCHAR)((const unsigned char *)name)[i];
        if (upper(c) != (WCHAR)root[i]) return none(ERROR_FILE_NOT_FOUND);
    }
    return pointer(LOCKED(RbtCertOpenStore(state, TRUE)));
}

HCERTSTORE WINAPI CertOpenSystemStoreA(HCRYPTPROV_LEGACY provider, LPCSTR name)
{
    return provider ? none((DWORD)E_INVALIDARG) : openSystem(name, FALSE);
}

HCERTSTORE WINAPI CertOpenSystemStoreW(HCRYPTPROV_LEGACY provider, LPCWSTR name)
{
    return provider ? none((DWORD)E_INVALIDARG) : openSystem(name, TRUE);
}

HCERTSTORE WINAPI CertOpenStore(LPCSTR kind, DWORD, HCRYPTPROV_LEGACY provider, DWORD flags, const void *para)
{
    // Flags that ask for no more than is given.
    const DWORD harmless = CERT_STORE_NO_CRYPT_RELEASE_FLAG | CERT_STORE_DEFER_CLOSE_UNTIL_LAST_FREE_FLAG |
                           CERT_STORE_MAXIMUM_ALLOWED_FLAG | CERT_STORE_OPEN_EXISTING_FLAG | CERT_STORE_READONLY_FLAG;
    const DWORD location = flags & CERT_SYSTEM_STORE_LOCATION_MASK;
    flags &= ~(harmless | CERT_SYSTEM_STORE_LOCATION_MASK);
    if (provider || flags) return none((DWORD)E_INVALIDARG);
    if (kind == CERT_STORE_PROV_MEMORY)
        return location ? none((DWORD)E_INVALIDARG) : pointer(LOCKED(RbtCertOpenStore(state, FALSE)));
    if (kind == CERT_STORE_PROV_SYSTEM_A || kind == CERT_STORE_PROV_SYSTEM_W) {
        if (location != CERT_SYSTEM_STORE_CURRENT_USER && location != CERT_SYSTEM_STORE_LOCAL_MACHINE)
            return none((DWORD)E_INVALIDARG);
        return openSystem(para, kind == CERT_STORE_PROV_SYSTEM_W);
    }
    return none(ERROR_FILE_NOT_FOUND);
}

HCERTSTORE WINAPI CertDuplicateStore(HCERTSTORE store) { return pointer(LOCKED(RbtCertDuplicateStore(state, store))); }

// CERT_CLOSE_STORE_FORCE_FLAG would free contexts still in use. They stay until they are freed.
BOOL WINAPI CertCloseStore(HCERTSTORE store, DWORD flags)
{
    if (!store) return TRUE;
    if (flags & ~(DWORD)(CERT_CLOSE_STORE_FORCE_FLAG | CERT_CLOSE_STORE_CHECK_FLAG)) return fail((DWORD)E_INVALIDARG);
    return LOCKED(RbtCertCloseStore(state, store, flags & CERT_CLOSE_STORE_CHECK_FLAG)) >= 0;
}

PCCERT_CONTEXT WINAPI CertEnumCertificatesInStore(HCERTSTORE store, PCCERT_CONTEXT previous)
{
    return pointer(LOCKED(RbtCertFind(state, store, CERT_FIND_ANY, NULL, previous)));
}

PCCERT_CONTEXT WINAPI CertFindCertificateInStore(HCERTSTORE store, DWORD encoding, DWORD flags, DWORD type,
                                                 const void *para, PCCERT_CONTEXT previous)
{
    // An impossible type makes RbtCertFind fail, and still release `previous`.
    const int64_t wanted = isX509(encoding) && !flags ? (int64_t)type : -1;
    return pointer(LOCKED(RbtCertFind(state, store, wanted, para, previous)));
}

BOOL WINAPI CertAddEncodedCertificateToStore(HCERTSTORE store, DWORD encoding, const BYTE *der, DWORD size,
                                             DWORD disposition, PCCERT_CONTEXT *out)
{
    if (out) *out = NULL;
    if (!isX509(encoding)) return fail((DWORD)E_INVALIDARG);
    const int64_t result = LOCKED(RbtCertAdd(state, store, der, size, disposition, out != NULL));
    if (out) *out = pointer(result);
    return result >= 0;
}

BOOL WINAPI CertAddCertificateContextToStore(HCERTSTORE store, PCCERT_CONTEXT context, DWORD disposition,
                                             PCCERT_CONTEXT *out)
{
    if (out) *out = NULL;
    // The extra reference both checks the handle and keeps the bytes in place.
    PCCERT_CONTEXT source = CertDuplicateCertificateContext(context);
    if (!source) return fail((DWORD)E_INVALIDARG);
    const int64_t result = LOCKED(RbtCertAdd(state, store, source->pbCertEncoded, source->cbCertEncoded, disposition, out != NULL));
    LOCKED(RbtCertFreeContext(state, source));
    if (out) *out = pointer(result);
    return result >= 0;
}

BOOL WINAPI CertDeleteCertificateFromStore(PCCERT_CONTEXT context)
{
    return LOCKED(RbtCertDelete(state, context)) >= 0;
}

// --- contexts ----------------------------------------------------------------------

PCCERT_CONTEXT WINAPI CertCreateCertificateContext(DWORD encoding, const BYTE *der, DWORD size)
{
    if (!isX509(encoding)) return none((DWORD)E_INVALIDARG);
    return pointer(LOCKED(RbtCertCreateContext(state, der, size)));
}

PCCERT_CONTEXT WINAPI CertDuplicateCertificateContext(PCCERT_CONTEXT context)
{
    return context ? pointer(LOCKED(RbtCertDuplicateContext(state, context))) : NULL;
}

BOOL WINAPI CertFreeCertificateContext(PCCERT_CONTEXT context)
{
    return !context || LOCKED(RbtCertFreeContext(state, context)) >= 0;
}

BOOL WINAPI CertCompareCertificate(DWORD encoding, PCERT_INFO a, PCERT_INFO b)
{
    return isX509(encoding) && a && b && RbtCertSameId(a, b);
}

BOOL WINAPI CertCompareCertificateName(DWORD encoding, PCERT_NAME_BLOB a, PCERT_NAME_BLOB b)
{
    return isX509(encoding) && a && b && RbtCertSameBlob(a, b);
}

// --- chains --------------------------------------------------------------------------

static BOOL isServerAuth(LPCSTR usage)
{
    static const char wanted[] = szOID_PKIX_KP_SERVER_AUTH;
    if ((uintptr_t)usage < 0x10000) return FALSE;
    int i = 0;
    while (wanted[i] && usage[i] == wanted[i]) ++i;
    return usage[i] == wanted[i];
}

// Server authentication is the only usage that can be required. A list of alternatives that has it
// is taken as asking for it, which accepts less than the caller would.
static BOOL usageFlags(const CERT_USAGE_MATCH *match, int64_t *flags)
{
    const DWORD count = match->Usage.cUsageIdentifier;
    DWORD found = 0;
    if (!count) return TRUE;
    if (match->dwType > USAGE_MATCH_TYPE_OR || !match->Usage.rgpszUsageIdentifier) return FALSE;
    for (DWORD i = 0; i < count; ++i) found += isServerAuth(match->Usage.rgpszUsageIdentifier[i]);
    *flags = 1; // flagServerAuth in NtTrustProvider.fs
    return match->dwType == USAGE_MATCH_TYPE_OR ? found > 0 : found == count;
}

BOOL WINAPI CertGetCertificateChain(HCERTCHAINENGINE engine, PCCERT_CONTEXT leaf, LPFILETIME time, HCERTSTORE additional,
                                    PCERT_CHAIN_PARA para, DWORD flags, LPVOID reserved, PCCERT_CHAIN_CONTEXT *out)
{
    const DWORD harmless = CERT_CHAIN_CACHE_END_CERT | CERT_CHAIN_CACHE_ONLY_URL_RETRIEVAL |
                           CERT_CHAIN_DISABLE_PASS1_QUALITY_FILTERING | CERT_CHAIN_RETURN_LOWER_QUALITY_CONTEXTS |
                           CERT_CHAIN_DISABLE_AUTH_ROOT_AUTO_UPDATE | CERT_CHAIN_DISABLE_MD2_MD4 | CERT_CHAIN_DISABLE_AIA |
                           CERT_CHAIN_REVOCATION_CHECK_CACHE_ONLY | CERT_CHAIN_REVOCATION_ACCUMULATIVE_TIMEOUT;
    const DWORD revocation = CERT_CHAIN_REVOCATION_CHECK_END_CERT | CERT_CHAIN_REVOCATION_CHECK_CHAIN |
                             CERT_CHAIN_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT;
    int64_t usage = 0, unknown = 0;
    if (!out) return fail((DWORD)E_INVALIDARG);
    *out = NULL;
    if (!para || para->cbSize < offsetof(CERT_CHAIN_PARA, RequestedIssuancePolicy) || para->cbSize > sizeof(*para) || reserved)
        return fail((DWORD)E_INVALIDARG);
    // Both predefined engines have the same roots: the grant's. The service's clock is the only one.
    if ((engine != HCCE_CURRENT_USER && engine != HCCE_LOCAL_MACHINE) || time || (flags & ~(harmless | revocation)))
        return fail(ERROR_NOT_SUPPORTED);
    if (!usageFlags(&para->RequestedUsage, &usage)) return fail(ERROR_NOT_SUPPORTED);
    if (para->cbSize >= offsetof(CERT_CHAIN_PARA, dwUrlRetrievalTimeout) && para->RequestedIssuancePolicy.Usage.cUsageIdentifier)
        return fail(ERROR_NOT_SUPPORTED);
    if (para->cbSize >= offsetof(CERT_CHAIN_PARA, dwStrongSignFlags) && para->pStrongSignPara)
        return fail(ERROR_NOT_SUPPORTED);
    if (flags & revocation) unknown |= CERT_CHAIN_POLICY_IGNORE_END_REV_UNKNOWN_FLAG;
    if (flags & (CERT_CHAIN_REVOCATION_CHECK_CHAIN | CERT_CHAIN_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT))
        unknown |= CERT_CHAIN_POLICY_IGNORE_CA_REV_UNKNOWN_FLAG;
    if (flags & CERT_CHAIN_REVOCATION_CHECK_CHAIN) unknown |= CERT_CHAIN_POLICY_IGNORE_ROOT_REV_UNKNOWN_FLAG;
    *out = pointer(LOCKED(RbtCertGetChain(state, leaf, additional, usage, unknown)));
    return *out != NULL;
}

PCCERT_CHAIN_CONTEXT WINAPI CertDuplicateCertificateChain(PCCERT_CHAIN_CONTEXT chain)
{
    return chain ? pointer(LOCKED(RbtCertDuplicateChain(state, chain))) : NULL;
}

void WINAPI CertFreeCertificateChain(PCCERT_CHAIN_CONTEXT chain)
{
    if (chain) LOCKED(RbtCertFreeChain(state, chain));
}

// The result is in status->dwError; FALSE means that the policy itself could not be applied. That
// sets dwError too, for a caller that only looks there.
BOOL WINAPI CertVerifyCertificateChainPolicy(LPCSTR policy, PCCERT_CHAIN_CONTEXT chain, PCERT_CHAIN_POLICY_PARA para,
                                             PCERT_CHAIN_POLICY_STATUS status)
{
    const WCHAR *host = NULL;
    if (!status || status->cbSize < offsetof(CERT_CHAIN_POLICY_STATUS, pvExtraPolicyStatus)) return fail((DWORD)E_INVALIDARG);
    status->dwError = (DWORD)TRUST_E_FAIL;
    status->lChainIndex = status->lElementIndex = -1;
    if (policy != CERT_CHAIN_POLICY_BASE && policy != CERT_CHAIN_POLICY_SSL) return fail(ERROR_FILE_NOT_FOUND);
    if (para && para->cbSize < sizeof(*para)) return fail((DWORD)E_INVALIDARG);
    // Only an unknown revocation status can be ignored.
    const DWORD flags = para ? para->dwFlags : 0;
    if (flags & ~(DWORD)CERT_CHAIN_POLICY_IGNORE_ALL_REV_UNKNOWN_FLAGS) return fail(ERROR_NOT_SUPPORTED);
    if (policy == CERT_CHAIN_POLICY_SSL) {
        // Without a name to check, this would accept any server that has a certificate.
        const SSL_EXTRA_CERT_CHAIN_POLICY_PARA *ssl = para ? para->pvExtraPolicyPara : NULL;
        if (!ssl || ssl->cbSize < sizeof(*ssl) || !ssl->pwszServerName) return fail((DWORD)E_INVALIDARG);
        if (ssl->dwAuthType != AUTHTYPE_SERVER || ssl->fdwChecks) return fail(ERROR_NOT_SUPPORTED);
        host = ssl->pwszServerName;
    }
    const int64_t result = LOCKED(RbtCertPolicy(state, chain, host, flags));
    if (result < 0) return FALSE;
    status->dwError = (DWORD)result;
    if (result) status->lChainIndex = status->lElementIndex = 0;
    return TRUE;
}

BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID terminating)
{
    if (reason == DLL_PROCESS_ATTACH) {
        InitializeCriticalSection(&lock);
        DisableThreadLibraryCalls(instance);
    } else if (reason == DLL_PROCESS_DETACH && !terminating) {
        RbtCertTeardown(state);
        DeleteCriticalSection(&lock);
    }
    return TRUE;
}
