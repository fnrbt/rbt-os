// An SDK consumer of crypt32.dll. "own" is the family of certificates whose two roots this process
// is granted; "other" has the same names, but its roots are granted to someone else.
#include "consumer.h"

enum { X509 = X509_ASN_ENCODING };
static const WCHAR wwwHost[] = L"www.example.test";

static BOOL same(const void *a, DWORD aSize, const void *b, DWORD bSize)
{
    if (aSize != bSize) return FALSE;
    for (DWORD i = 0; i < aSize; ++i)
        if (((const BYTE *)a)[i] != ((const BYTE *)b)[i]) return FALSE;
    return TRUE;
}

static PCCERT_CONTEXT open(const char *name)
{
    uint32_t size;
    const uint8_t *der = host->file(name, &size);
    PCCERT_CONTEXT context = CertCreateCertificateContext(X509 | PKCS_7_ASN_ENCODING, der, size);
    CHECK(context && context->dwCertEncodingType == X509 && context->hCertStore == NULL);
    CHECK(context->pbCertEncoded != der && same(context->pbCertEncoded, context->cbCertEncoded, der, size));
    host->unmap(der, size); // The context has its own copy.
    return context;
}

static HCERTSTORE memory(void)
{
    HCERTSTORE store = CertOpenStore(CERT_STORE_PROV_MEMORY, 0, 0, 0, NULL);
    CHECK(store);
    return store;
}

static void put(HCERTSTORE store, const char *name)
{
    PCCERT_CONTEXT context = open(name);
    CHECK(CertAddCertificateContextToStore(store, context, CERT_STORE_ADD_ALWAYS, NULL));
    CHECK(CertFreeCertificateContext(context));
}

static int count(HCERTSTORE store)
{
    int n = 0;
    for (PCCERT_CONTEXT at = NULL; (at = CertEnumCertificatesInStore(store, at)); ++n) CHECK(at->hCertStore == store);
    CHECK(host->getError() == (DWORD)CRYPT_E_NOT_FOUND);
    return n;
}

// --- CERT_INFO, against what .NET reads from the same certificate --------------------

static const uint8_t *field(const uint8_t **at)
{
    const uint8_t *start = *at;
    *at += 4 + *(const UNALIGNED uint32_t *)start;
    return start;
}

static void checkBlob(const uint8_t **at, const void *data, DWORD size)
{
    const uint8_t *wanted = field(at);
    CHECK(same(wanted + 4, *(const UNALIGNED uint32_t *)wanted, data, size));
}

static void checkText(const uint8_t **at, LPCSTR text)
{
    DWORD size = 0;
    while (text[size]) ++size;
    checkBlob(at, text, size);
}

static void parsing(void)
{
    static const char *const names[][2] = {
        {"own/root.der", "own/root.info"}, {"own/bigroot.der", "own/bigroot.info"}, {"own/ca.der", "own/ca.info"},
        {"own/leaf.der", "own/leaf.info"}, {"own/bigleaf.der", "own/bigleaf.info"}, {"own/wrongusage.der", "own/wrongusage.info"}};
    for (int i = 0; i < (int)ARRAYSIZE(names); ++i) {
        PCCERT_CONTEXT context = open(names[i][0]);
        const CERT_INFO *info = context->pCertInfo;
        uint32_t size;
        const uint8_t *file = host->file(names[i][1], &size), *at = file;
        CHECK(info->dwVersion == CERT_V3);
        checkBlob(&at, &info->NotBefore, sizeof info->NotBefore);
        checkBlob(&at, &info->NotAfter, sizeof info->NotAfter);
        checkBlob(&at, info->SerialNumber.pbData, info->SerialNumber.cbData);
        checkBlob(&at, info->Issuer.pbData, info->Issuer.cbData);
        checkBlob(&at, info->Subject.pbData, info->Subject.cbData);
        checkText(&at, info->SignatureAlgorithm.pszObjId);
        checkText(&at, info->SubjectPublicKeyInfo.Algorithm.pszObjId);
        checkBlob(&at, info->SubjectPublicKeyInfo.Algorithm.Parameters.pbData, info->SubjectPublicKeyInfo.Algorithm.Parameters.cbData);
        checkBlob(&at, info->SubjectPublicKeyInfo.PublicKey.pbData, info->SubjectPublicKeyInfo.PublicKey.cbData);
        CHECK(info->SubjectPublicKeyInfo.PublicKey.cUnusedBits == 0);
        CHECK(!info->IssuerUniqueId.cbData && !info->SubjectUniqueId.cbData && info->cExtension > 0);
        for (DWORD e = 0; e < info->cExtension; ++e) {
            const CERT_EXTENSION *extension = &info->rgExtension[e];
            checkText(&at, extension->pszObjId);
            checkBlob(&at, &extension->fCritical, sizeof extension->fCritical);
            checkBlob(&at, extension->Value.pbData, extension->Value.cbData);
        }
        CHECK(at == file + size);
        host->unmap(file, size);
        CHECK(CertFreeCertificateContext(context));
    }
}

// Neither a truncated nor a damaged certificate may be read past its end.
static void malformed(void)
{
    uint32_t size;
    const uint8_t *der = host->file("own/leaf.der", &size);
    for (uint32_t length = 0; length <= size + 1; ++length) {
        if (length == size) continue;
        uint8_t *cut = host->exact(length ? length : 1);
        for (uint32_t i = 0; i < length; ++i) cut[i] = i < size ? der[i] : 0;
        FAILS(CertCreateCertificateContext(X509, cut, length), length ? CRYPT_E_ASN1_CORRUPT : E_INVALIDARG);
        host->unmap(cut, length ? length : 1);
    }
    uint8_t *damaged = host->exact(size);
    static const uint8_t values[] = {0x00, 0x7f, 0x80, 0x81, 0x84, 0xff};
    for (uint32_t i = 0; i < size; ++i) damaged[i] = der[i];
    int refused = 0;
    for (uint32_t i = 0; i < size; ++i) {
        for (int v = 0; v < (int)sizeof values; ++v) {
            damaged[i] = values[v];
            PCCERT_CONTEXT context = CertCreateCertificateContext(X509, damaged, size);
            if (!context) ++refused;
            else CHECK(CertFreeCertificateContext(context));
        }
        damaged[i] = der[i];
    }
    CHECK(refused > 100);
    host->unmap(damaged, size);
    host->unmap(der, size);
    CHECK(host->allocations() == 0);
    FAILS(CertCreateCertificateContext(X509, NULL, 100), E_INVALIDARG);
    FAILS(CertCreateCertificateContext(0, (const BYTE *)"", 1), E_INVALIDARG);
}

// --- memory stores and lifetimes ---------------------------------------------------

static void lifetimes(void)
{
    HCERTSTORE store = memory();
    PCCERT_CONTEXT ca = open("own/ca.der"), leaf = open("own/leaf.der"), kept, again, found;

    // Every reference counts, and a stale handle is refused instead of followed.
    CHECK(CertDuplicateCertificateContext(leaf) == leaf);
    CHECK(CertFreeCertificateContext(leaf));
    CHECK(leaf->pCertInfo->dwVersion == CERT_V3);
    CHECK(CertFreeCertificateContext(leaf));
    FAILS(CertFreeCertificateContext(leaf), E_INVALIDARG);
    FAILS(CertDuplicateCertificateContext(leaf), E_INVALIDARG);
    CHECK(CertFreeCertificateContext(NULL) && !CertDuplicateCertificateContext(NULL));
    leaf = open("own/leaf.der");

    // The store has copies of its own.
    CHECK(CertAddCertificateContextToStore(store, ca, CERT_STORE_ADD_NEW, &kept));
    CHECK(kept != ca && kept->hCertStore == store && kept->pbCertEncoded != ca->pbCertEncoded);
    FAILS(CertAddCertificateContextToStore(store, ca, CERT_STORE_ADD_NEW, NULL), CRYPT_E_EXISTS);
    CHECK(CertAddCertificateContextToStore(store, ca, CERT_STORE_ADD_USE_EXISTING, &again) && again == kept);
    CHECK(CertFreeCertificateContext(again));
    CHECK(CertAddEncodedCertificateToStore(store, X509, leaf->pbCertEncoded, leaf->cbCertEncoded, CERT_STORE_ADD_ALWAYS, NULL));
    FAILS(CertAddEncodedCertificateToStore(store, X509, leaf->pbCertEncoded, leaf->cbCertEncoded - 1, CERT_STORE_ADD_ALWAYS, NULL), CRYPT_E_ASN1_CORRUPT);
    FAILS(CertAddCertificateContextToStore(store, ca, 9, NULL), E_INVALIDARG);
    CHECK(count(store) == 2);

    // Finding
    found = CertFindCertificateInStore(store, X509, 0, CERT_FIND_EXISTING, leaf, NULL);
    CHECK(found && found != leaf && CertCompareCertificate(X509, found->pCertInfo, leaf->pCertInfo));
    CHECK(!CertCompareCertificate(X509, found->pCertInfo, ca->pCertInfo));
    CHECK(CertCompareCertificateName(X509, &leaf->pCertInfo->Issuer, &ca->pCertInfo->Subject));
    CHECK(!CertCompareCertificateName(X509, &leaf->pCertInfo->Issuer, &ca->pCertInfo->Issuer));
    FAILS(CertFindCertificateInStore(store, X509, 0, CERT_FIND_EXISTING, leaf, found), CRYPT_E_NOT_FOUND); // Frees found.
    FAILS(CertFreeCertificateContext(found), E_INVALIDARG); // The store still has it, but nobody holds it.
    const void *const paras[][2] = {{(void *)(INT_PTR)CERT_FIND_ISSUER_OF, leaf},
                                    {(void *)(INT_PTR)CERT_FIND_SUBJECT_NAME, &ca->pCertInfo->Subject},
                                    {(void *)(INT_PTR)CERT_FIND_ISSUER_NAME, &ca->pCertInfo->Issuer},
                                    {(void *)(INT_PTR)CERT_FIND_SUBJECT_CERT, ca->pCertInfo}};
    for (int i = 0; i < 4; ++i) {
        found = CertFindCertificateInStore(store, X509, 0, (DWORD)(INT_PTR)paras[i][0], paras[i][1], NULL);
        CHECK(found == kept);
        CHECK(CertFreeCertificateContext(found));
    }
    FAILS(CertFindCertificateInStore(store, X509, 0, CERT_FIND_SHA1_HASH, leaf, NULL), E_INVALIDARG);

    // Deleting ends membership, not the references to the context, nor a walk that is there.
    CHECK(CertDuplicateCertificateContext(kept));
    found = CertEnumCertificatesInStore(store, NULL);
    CHECK(found == kept);
    CHECK(CertDeleteCertificateFromStore(kept));
    CHECK(found->hCertStore == store && found->cbCertEncoded == ca->cbCertEncoded);
    found = CertEnumCertificatesInStore(store, found);
    CHECK(found && CertCompareCertificate(X509, found->pCertInfo, leaf->pCertInfo));
    CHECK(count(store) == 1);
    CHECK(CertDeleteCertificateFromStore(ca) == FALSE); // Not in a store; freed all the same.
    FAILS(CertFreeCertificateContext(ca), E_INVALIDARG);

    // A context outlives the closing of its store, and keeps it usable.
    CHECK(CertDuplicateStore(store) == store);
    CHECK(CertCloseStore(store, CERT_CLOSE_STORE_CHECK_FLAG)); // Not the last reference
    FAILS(CertCloseStore(store, CERT_CLOSE_STORE_CHECK_FLAG), CRYPT_E_PENDING_CLOSE);
    FAILS(CertCloseStore(store, 0), ERROR_INVALID_HANDLE);
    CHECK(found->pCertInfo->dwVersion == CERT_V3 && count(found->hCertStore) == 1);
    CHECK(kept->pCertInfo->cExtension > 0);
    CHECK(CertFreeCertificateContext(kept));
    CHECK(CertFreeCertificateContext(found));
    FAILS(CertEnumCertificatesInStore(store, NULL), ERROR_INVALID_HANDLE);
    FAILS(CertDuplicateStore(store), ERROR_INVALID_HANDLE);
    FAILS(CertCloseStore((HCERTSTORE)leaf, 0), ERROR_INVALID_HANDLE); // Not a store
    FAILS(CertCloseStore((HCERTSTORE)0x1234, 0), ERROR_INVALID_HANDLE);
    CHECK(CertCloseStore(NULL, 0));

    // Even a forced close leaves the contexts in use alone.
    store = memory();
    CHECK(CertAddCertificateContextToStore(store, leaf, CERT_STORE_ADD_ALWAYS, &kept));
    CHECK(CertCloseStore(store, CERT_CLOSE_STORE_FORCE_FLAG));
    CHECK(kept->pCertInfo->dwVersion == CERT_V3);
    CHECK(CertFreeCertificateContext(kept));

    // A context of one store cannot continue a walk of another, and is released.
    HCERTSTORE first = memory(), second = memory();
    put(first, "own/leaf.der");
    put(second, "own/leaf.der");
    FAILS(CertEnumCertificatesInStore(second, CertEnumCertificatesInStore(first, NULL)), E_INVALIDARG);
    CHECK(CertCloseStore(first, CERT_CLOSE_STORE_CHECK_FLAG));
    CHECK(CertCloseStore(second, CERT_CLOSE_STORE_CHECK_FLAG));
    CHECK(CertFreeCertificateContext(leaf));
    CHECK(host->allocations() == 0);

    FAILS(CertOpenStore(CERT_STORE_PROV_MEMORY, 0, 1, 0, NULL), E_INVALIDARG);
    FAILS(CertOpenStore(CERT_STORE_PROV_MEMORY, 0, 0, CERT_STORE_DELETE_FLAG, NULL), E_INVALIDARG);
    FAILS(CertOpenStore((LPCSTR)8, 0, 0, 0, L"C:\\roots.sst"), ERROR_FILE_NOT_FOUND);
}

// --- the root store ------------------------------------------------------------------

static void rootStore(void)
{
    HCERTSTORE stores[] = {
        CertOpenSystemStoreA(0, "Root"), CertOpenSystemStoreW(0, L"ROOT"),
        CertOpenStore(CERT_STORE_PROV_SYSTEM_A, 0, 0, CERT_SYSTEM_STORE_CURRENT_USER | CERT_STORE_READONLY_FLAG, "root"),
        CertOpenStore(CERT_STORE_PROV_SYSTEM_W, 0, 0, CERT_SYSTEM_STORE_LOCAL_MACHINE, L"root")};
    PCCERT_CONTEXT root = open("own/root.der"), big = open("own/bigroot.der"), other = open("other/root.der"), leaf = open("own/leaf.der");
    CHECK(CertCompareCertificateName(X509, &root->pCertInfo->Subject, &other->pCertInfo->Subject));
    for (int i = 0; i < 4; ++i) {
        CHECK(stores[i]);
        // Exactly the granted roots, in order.
        PCCERT_CONTEXT at = CertEnumCertificatesInStore(stores[i], NULL);
        CHECK(at && same(at->pbCertEncoded, at->cbCertEncoded, root->pbCertEncoded, root->cbCertEncoded));
        at = CertEnumCertificatesInStore(stores[i], at);
        CHECK(at && at->cbCertEncoded > 4096 && same(at->pbCertEncoded, at->cbCertEncoded, big->pbCertEncoded, big->cbCertEncoded));
        FAILS(CertEnumCertificatesInStore(stores[i], at), CRYPT_E_NOT_FOUND);
        FAILS(CertFindCertificateInStore(stores[i], X509, 0, CERT_FIND_EXISTING, other, NULL), CRYPT_E_NOT_FOUND);

        // Nothing can be added, replaced or removed.
        for (DWORD disposition = 0; disposition <= 7; ++disposition) {
            PCCERT_CONTEXT out = root;
            FAILS(CertAddCertificateContextToStore(stores[i], other, disposition, &out), E_ACCESSDENIED);
            CHECK(!out);
            FAILS(CertAddCertificateContextToStore(stores[i], root, disposition, NULL), E_ACCESSDENIED);
            FAILS(CertAddEncodedCertificateToStore(stores[i], X509, other->pbCertEncoded, other->cbCertEncoded, disposition, NULL), E_ACCESSDENIED);
        }
        FAILS(CertDeleteCertificateFromStore(CertEnumCertificatesInStore(stores[i], NULL)), E_ACCESSDENIED);
        CHECK(count(stores[i]) == 2);
    }
    for (int i = 0; i < 4; ++i) CHECK(CertCloseStore(stores[i], CERT_CLOSE_STORE_CHECK_FLAG));
    FAILS(CertOpenSystemStoreW(0, L"MY"), ERROR_FILE_NOT_FOUND);
    FAILS(CertOpenSystemStoreW(0, L"ROOT2"), ERROR_FILE_NOT_FOUND);
    FAILS(CertOpenSystemStoreA(0, "CA"), ERROR_FILE_NOT_FOUND);
    FAILS(CertOpenSystemStoreA(0, NULL), E_INVALIDARG);
    FAILS(CertOpenStore(CERT_STORE_PROV_SYSTEM_W, 0, 0, 0, L"ROOT"), E_INVALIDARG);
    FAILS(CertOpenStore(CERT_STORE_PROV_SYSTEM_W, 0, 0, CERT_SYSTEM_STORE_CURRENT_USER | CERT_STORE_CREATE_NEW_FLAG, L"ROOT"), E_INVALIDARG);
    CHECK(CertFreeCertificateContext(root) && CertFreeCertificateContext(big));
    CHECK(CertFreeCertificateContext(other) && CertFreeCertificateContext(leaf));
    CHECK(host->allocations() == 0);
}

// --- chains ----------------------------------------------------------------------------

static PCCERT_CHAIN_CONTEXT chainOf(PCCERT_CONTEXT leaf, HCERTSTORE store, DWORD flags)
{
    CERT_CHAIN_PARA para = {.cbSize = sizeof para};
    PCCERT_CHAIN_CONTEXT chain = NULL;
    CHECK(CertGetCertificateChain(NULL, leaf, NULL, store, &para, flags, NULL, &chain));
    CHECK(chain && chain->cbSize == sizeof *chain && chain->cChain == 1 && chain->rgpChain[0]->cbSize == sizeof(CERT_SIMPLE_CHAIN));
    CHECK(chain->rgpChain[0]->TrustStatus.dwErrorStatus == chain->TrustStatus.dwErrorStatus);
    CHECK(chain->rgpChain[0]->cElement >= 1);
    PCCERT_CONTEXT first = chain->rgpChain[0]->rgpElement[0]->pCertContext;
    CHECK(same(first->pbCertEncoded, first->cbCertEncoded, leaf->pbCertEncoded, leaf->cbCertEncoded));
    return chain;
}

static DWORD base(PCCERT_CHAIN_CONTEXT chain, DWORD flags)
{
    CERT_CHAIN_POLICY_PARA para = {.cbSize = sizeof para, .dwFlags = flags};
    CERT_CHAIN_POLICY_STATUS status = {.cbSize = sizeof status};
    CHECK(CertVerifyCertificateChainPolicy(CERT_CHAIN_POLICY_BASE, chain, &para, &status));
    return status.dwError;
}

static DWORD ssl(PCCERT_CHAIN_CONTEXT chain, const WCHAR *name)
{
    SSL_EXTRA_CERT_CHAIN_POLICY_PARA extra = {.cbSize = sizeof extra, .dwAuthType = AUTHTYPE_SERVER, .pwszServerName = (WCHAR *)name};
    CERT_CHAIN_POLICY_PARA para = {.cbSize = sizeof para, .pvExtraPolicyPara = &extra};
    CERT_CHAIN_POLICY_STATUS status = {.cbSize = sizeof status};
    CHECK(CertVerifyCertificateChainPolicy(CERT_CHAIN_POLICY_SSL, chain, &para, &status));
    return status.dwError;
}

static void checkTrusted(PCCERT_CHAIN_CONTEXT chain, const char *caName, const char *rootName)
{
    static const DWORD info[] = {CERT_TRUST_HAS_NAME_MATCH_ISSUER, CERT_TRUST_HAS_NAME_MATCH_ISSUER, CERT_TRUST_IS_SELF_SIGNED};
    PCCERT_CONTEXT wanted[] = {NULL, open(caName), open(rootName)};
    CHECK(chain->TrustStatus.dwErrorStatus == CERT_TRUST_NO_ERROR);
    CHECK(chain->rgpChain[0]->cElement == 3);
    for (int i = 0; i < 3; ++i) {
        const CERT_CHAIN_ELEMENT *element = chain->rgpChain[0]->rgpElement[i];
        CHECK(element->cbSize == sizeof *element && !element->TrustStatus.dwErrorStatus && element->TrustStatus.dwInfoStatus == info[i]);
        if (!wanted[i]) continue;
        CHECK(same(element->pCertContext->pbCertEncoded, element->pCertContext->cbCertEncoded, wanted[i]->pbCertEncoded, wanted[i]->cbCertEncoded));
        CHECK(CertFreeCertificateContext(wanted[i]));
    }
}

static void checkUntrusted(PCCERT_CHAIN_CONTEXT chain, DWORD status, DWORD error)
{
    CHECK(chain->TrustStatus.dwErrorStatus == status);
    CHECK(chain->rgpChain[0]->cElement == 1 && chain->rgpChain[0]->rgpElement[0]->TrustStatus.dwErrorStatus == status);
    CHECK(base(chain, 0) == error && ssl(chain, wwwHost) == error);
    CertFreeCertificateChain(chain);
}

// Every way to be refused. `extra` goes in the additional store.
static void refuse(const char *leafName, const char *const *extra)
{
    HCERTSTORE store = memory();
    for (; *extra; ++extra) put(store, *extra);
    PCCERT_CONTEXT leaf = open(leafName);
    checkUntrusted(chainOf(leaf, store, 0), CERT_TRUST_IS_PARTIAL_CHAIN, (DWORD)CERT_E_CHAINING);
    CHECK(CertFreeCertificateContext(leaf));
    CHECK(CertCloseStore(store, CERT_CLOSE_STORE_CHECK_FLAG));
}

static void chains(void)
{
    // Both authorities have the same name; only one key issued the leaf.
    HCERTSTORE store = memory();
    put(store, "other/ca.der");
    put(store, "own/bigca.der");
    put(store, "own/ca.der");
    PCCERT_CONTEXT leaf = open("own/leaf.der");
    PCCERT_CHAIN_CONTEXT chain = chainOf(leaf, store, 0);
    CHECK(CertDuplicateCertificateChain(chain) == chain);
    CertFreeCertificateChain(chain);
    // The chain keeps what it shows.
    CHECK(CertFreeCertificateContext(leaf));
    FAILS(CertCloseStore(store, CERT_CLOSE_STORE_CHECK_FLAG), CRYPT_E_PENDING_CLOSE);
    checkTrusted(chain, "own/ca.der", "own/root.der");
    CHECK(base(chain, 0) == 0);

    // Names
    CHECK(ssl(chain, wwwHost) == 0 && ssl(chain, L"WWW.Example.Test") == 0 && ssl(chain, L"192.0.2.7") == 0);
    static const WCHAR *const wrong[] = {L"other.example.test", L"example.test", L"www.example.test.evil", L"192.0.2.8", L"", L"*",
                                         L"Leaf", L"www.example.test ", L"www.ex\u00e4mple.test"};
    for (int i = 0; i < (int)ARRAYSIZE(wrong); ++i) CHECK(ssl(chain, wrong[i]) == (DWORD)CERT_E_CN_NO_MATCH);
    WCHAR longName[400];
    for (int i = 0; i < 399; ++i) longName[i] = 'a';
    longName[399] = 0;
    CHECK(ssl(chain, longName) == (DWORD)CERT_E_CN_NO_MATCH);

    // Whatever would skip a check is refused, and dwError never reads as success.
    CERT_CHAIN_POLICY_STATUS status = {.cbSize = sizeof status};
    SSL_EXTRA_CERT_CHAIN_POLICY_PARA extra = {.cbSize = sizeof extra, .dwAuthType = AUTHTYPE_SERVER};
    CERT_CHAIN_POLICY_PARA para = {.cbSize = sizeof para, .pvExtraPolicyPara = &extra};
#define REFUSED(policy, error) do { status.dwError = 0; \
        FAILS(CertVerifyCertificateChainPolicy(policy, chain, &para, &status), error); CHECK(status.dwError != 0); } while (0)
    REFUSED(CERT_CHAIN_POLICY_SSL, E_INVALIDARG); // No name
    extra.pwszServerName = (WCHAR *)wwwHost;
    extra.fdwChecks = 0x1000; // SECURITY_FLAG_IGNORE_CERT_CN_INVALID
    REFUSED(CERT_CHAIN_POLICY_SSL, ERROR_NOT_SUPPORTED);
    extra.fdwChecks = 0;
    extra.dwAuthType = AUTHTYPE_CLIENT;
    REFUSED(CERT_CHAIN_POLICY_SSL, ERROR_NOT_SUPPORTED);
    extra.dwAuthType = AUTHTYPE_SERVER;
    para.dwFlags = CERT_CHAIN_POLICY_ALLOW_UNKNOWN_CA_FLAG;
    REFUSED(CERT_CHAIN_POLICY_SSL, ERROR_NOT_SUPPORTED);
    REFUSED(CERT_CHAIN_POLICY_BASE, ERROR_NOT_SUPPORTED);
    para.dwFlags = 0;
    REFUSED(CERT_CHAIN_POLICY_AUTHENTICODE, ERROR_FILE_NOT_FOUND);
    REFUSED(CERT_CHAIN_POLICY_MICROSOFT_ROOT, ERROR_FILE_NOT_FOUND);
    para.pvExtraPolicyPara = NULL;
    REFUSED(CERT_CHAIN_POLICY_SSL, E_INVALIDARG);
    CertFreeCertificateChain(chain);
    REFUSED(CERT_CHAIN_POLICY_BASE, E_INVALIDARG); // Stale
    CHECK(host->allocations() == 0);

    // The leaf's own store serves as well as an additional one. Neither chain fits one service call.
    store = memory();
    put(store, "own/bigca.der");
    put(store, "own/bigleaf.der");
    leaf = open("own/bigleaf.der");
    PCCERT_CONTEXT mine = CertFindCertificateInStore(store, X509, 0, CERT_FIND_EXISTING, leaf, NULL);
    CHECK(mine);
    chain = chainOf(mine, NULL, 0);
    checkTrusted(chain, "own/bigca.der", "own/bigroot.der");
    CHECK(ssl(chain, wwwHost) == 0);
    CertFreeCertificateChain(chain);
    checkUntrusted(chainOf(leaf, NULL, 0), CERT_TRUST_IS_PARTIAL_CHAIN, (DWORD)CERT_E_CHAINING);
    CHECK(CertFreeCertificateContext(mine) && CertFreeCertificateContext(leaf));
    CHECK(CertCloseStore(store, CERT_CLOSE_STORE_CHECK_FLAG));

    // Refused. Bringing the other family's root along does not make it trusted.
    refuse("other/leaf.der", (const char *const[]){"other/ca.der", NULL});
    refuse("other/leaf.der", (const char *const[]){"other/ca.der", "other/root.der", "own/ca.der", "own/root.der", NULL});
    refuse("other/bigleaf.der", (const char *const[]){"other/bigca.der", "other/bigroot.der", NULL});
    refuse("own/leaf.der", (const char *const[]){NULL});
    refuse("own/leaf.der", (const char *const[]){"other/ca.der", "other/root.der", NULL});
    refuse("own/tampered.der", (const char *const[]){"own/ca.der", NULL});
    refuse("own/expired.der", (const char *const[]){"own/ca.der", NULL});
    refuse("other/root.der", (const char *const[]){"other/root.der", NULL});
    CHECK(host->allocations() == 0);
}

static void usages(void)
{
    HCERTSTORE store = memory();
    put(store, "own/ca.der");
    PCCERT_CONTEXT leaf = open("own/leaf.der"), wrong = open("own/wrongusage.der");
    LPSTR ids[] = {(LPSTR)szOID_PKIX_KP_CODE_SIGNING, (LPSTR)szOID_PKIX_KP_SERVER_AUTH};
    CERT_CHAIN_PARA para = {.cbSize = sizeof para, .RequestedUsage = {USAGE_MATCH_TYPE_OR, {2, ids}}};
    PCCERT_CHAIN_CONTEXT chain;
#define GET(leaf_) CertGetCertificateChain(NULL, leaf_, NULL, store, &para, 0, NULL, &chain)

    CHECK(GET(leaf));
    checkTrusted(chain, "own/ca.der", "own/root.der");
    CertFreeCertificateChain(chain);
    CHECK(GET(wrong));
    checkUntrusted(chain, CERT_TRUST_IS_NOT_VALID_FOR_USAGE, (DWORD)CERT_E_WRONG_USAGE);
    para.RequestedUsage.dwType = USAGE_MATCH_TYPE_AND;
    FAILS(GET(leaf), ERROR_NOT_SUPPORTED);
    CHECK(!chain);
    para.RequestedUsage.Usage.cUsageIdentifier = 1; // Code signing alone
    FAILS(GET(leaf), ERROR_NOT_SUPPORTED);

    // Without a usage the chain is fine, but not for a server.
    chain = chainOf(wrong, store, 0);
    CHECK(chain->TrustStatus.dwErrorStatus == 0 && base(chain, 0) == 0 && ssl(chain, wwwHost) == (DWORD)CERT_E_WRONG_USAGE);
    CertFreeCertificateChain(chain);

    // Revocation cannot be checked, and that shows.
    const DWORD unknown = CERT_TRUST_REVOCATION_STATUS_UNKNOWN | CERT_TRUST_IS_OFFLINE_REVOCATION;
    chain = chainOf(leaf, store, CERT_CHAIN_REVOCATION_CHECK_CHAIN_EXCLUDE_ROOT);
    CHECK(chain->TrustStatus.dwErrorStatus == unknown && chain->rgpChain[0]->cElement == 3);
    CHECK(ssl(chain, wwwHost) == (DWORD)CRYPT_E_REVOCATION_OFFLINE);
    CHECK(base(chain, CERT_CHAIN_POLICY_IGNORE_END_REV_UNKNOWN_FLAG) == (DWORD)CRYPT_E_REVOCATION_OFFLINE);
    CHECK(base(chain, CERT_CHAIN_POLICY_IGNORE_ALL_REV_UNKNOWN_FLAGS) == 0);
    CertFreeCertificateChain(chain);

    // Requests that would be ignored on success are errors.
    CERT_CHAIN_PARA plain = {.cbSize = sizeof plain};
    FILETIME time = {0, 0x1d00000};
    BYTE strong[64] = {0};
    chain = (PCCERT_CHAIN_CONTEXT)leaf;
    FAILS(CertGetCertificateChain(NULL, leaf, &time, store, &plain, 0, NULL, &chain), ERROR_NOT_SUPPORTED);
    CHECK(!chain);
    FAILS(CertGetCertificateChain((HCERTCHAINENGINE)0x1000, leaf, NULL, store, &plain, 0, NULL, &chain), ERROR_NOT_SUPPORTED);
    FAILS(CertGetCertificateChain(NULL, leaf, NULL, store, &plain, CERT_CHAIN_TIMESTAMP_TIME, NULL, &chain), ERROR_NOT_SUPPORTED);
    FAILS(CertGetCertificateChain(NULL, leaf, NULL, store, NULL, 0, NULL, &chain), E_INVALIDARG);
    FAILS(CertGetCertificateChain(NULL, leaf, NULL, store, &plain, 0, NULL, NULL), E_INVALIDARG);
    FAILS(CertGetCertificateChain(NULL, leaf, NULL, (HCERTSTORE)leaf, &plain, 0, NULL, &chain), ERROR_INVALID_HANDLE);
    FAILS(CertGetCertificateChain(NULL, (PCCERT_CONTEXT)store, NULL, store, &plain, 0, NULL, &chain), E_INVALIDARG);
    *(void **)((BYTE *)&plain + 80) = strong; // pStrongSignPara
    plain.cbSize = 96;
    FAILS(CertGetCertificateChain(NULL, leaf, NULL, store, &plain, 0, NULL, &chain), ERROR_NOT_SUPPORTED);
    CHECK(CertFreeCertificateContext(leaf) && CertFreeCertificateContext(wrong));
    CHECK(CertCloseStore(store, CERT_CLOSE_STORE_CHECK_FLAG));
    CHECK(host->allocations() == 0);
}

// Staged chains of concurrent callers must not mix: that could accept one for the other.
static void WINAPI_ABI racer(void *argument)
{
    static const char *const names[][2] = {{"own/bigleaf.der", "own/bigca.der"}, {"other/bigleaf.der", "other/bigca.der"}};
    const int which = (int)(INT_PTR)argument & 1;
    HCERTSTORE store = memory();
    put(store, names[which][1]);
    PCCERT_CONTEXT leaf = open(names[which][0]);
    for (int i = 0; i < 25; ++i) {
        PCCERT_CHAIN_CONTEXT chain = chainOf(leaf, store, 0);
        CHECK(chain->TrustStatus.dwErrorStatus == (which ? CERT_TRUST_IS_PARTIAL_CHAIN : CERT_TRUST_NO_ERROR));
        CHECK((ssl(chain, wwwHost) == 0) == !which);
        CertFreeCertificateChain(chain);
    }
    CHECK(CertFreeCertificateContext(leaf));
    CHECK(CertCloseStore(store, CERT_CLOSE_STORE_CHECK_FLAG));
}

static void threads(void)
{
    int64_t running[4];
    for (int i = 0; i < 4; ++i) running[i] = host->thread(racer, (void *)(INT_PTR)i);
    for (int i = 0; i < 4; ++i) host->join(running[i]);
    CHECK(host->allocations() == 0);
}

// Without a grant, or after its end, there are no roots and no chains. Contexts and memory
// stores need no authority.
static void denied(void)
{
    CERT_CHAIN_PARA para = {.cbSize = sizeof para};
    PCCERT_CHAIN_CONTEXT chain = NULL;
    HCERTSTORE store = memory();
    PCCERT_CONTEXT leaf = open("own/leaf.der");
    put(store, "own/ca.der");
    put(store, "own/root.der");
    FAILS(CertOpenSystemStoreW(0, L"ROOT"), ERROR_ACCESS_DENIED);
    FAILS(CertOpenStore(CERT_STORE_PROV_SYSTEM_A, 0, 0, CERT_SYSTEM_STORE_CURRENT_USER, "ROOT"), ERROR_ACCESS_DENIED);
    FAILS(CertGetCertificateChain(NULL, leaf, NULL, store, &para, 0, NULL, &chain), ERROR_ACCESS_DENIED);
    CHECK(!chain && count(store) == 2);
    CHECK(CertFreeCertificateContext(leaf));
    CHECK(CertCloseStore(store, CERT_CLOSE_STORE_CHECK_FLAG));
}

static void revocation(void)
{
    HCERTSTORE store = memory(), roots = CertOpenSystemStoreW(0, L"ROOT");
    put(store, "own/ca.der");
    PCCERT_CONTEXT leaf = open("own/leaf.der");
    PCCERT_CHAIN_CONTEXT chain = chainOf(leaf, store, 0);
    CHECK(roots && base(chain, 0) == 0 && ssl(chain, wwwHost) == 0);
    host->revoke();
    CHECK(base(chain, 0) == (DWORD)CERT_E_UNTRUSTEDROOT && ssl(chain, wwwHost) == (DWORD)CERT_E_UNTRUSTEDROOT);
    CHECK(count(roots) == 2); // A snapshot, which no longer means trust.
    CERT_CHAIN_PARA para = {.cbSize = sizeof para};
    PCCERT_CHAIN_CONTEXT again;
    FAILS(CertGetCertificateChain(NULL, leaf, NULL, roots, &para, 0, NULL, &again), ERROR_ACCESS_DENIED);
    CertFreeCertificateChain(chain);
    CHECK(CertFreeCertificateContext(leaf));
    CHECK(CertCloseStore(store, CERT_CLOSE_STORE_CHECK_FLAG) && CertCloseStore(roots, CERT_CLOSE_STORE_CHECK_FLAG));
    CHECK(host->allocations() == 0);
}

void run(void)
{
    parsing();
    malformed();
    lifetimes();
    if (host->mode[0] == 't') {
        rootStore();
        chains();
        usages();
        threads();
        revocation();
    }
    denied();
}
