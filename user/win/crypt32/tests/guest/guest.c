/* An ordinary Win64 CryptoAPI client for the guest. It imports only crypt32.dll and kernel32.dll,
 * and knows nothing of the service behind them. guest.sh builds two programs from this file:
 *   trustguest.exe expects a launch whose trust grant has fixtures/a/root.der as its only root.
 *   trustdeny.exe (TRUST_DENY) expects a launch without a trust grant.
 * The certificates are compiled in, so neither reads a file.
 *
 * Exit status: 0, or the failed stage << 24 | the low 24 bits of the error, if there is one. */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <wincrypt.h>

static const BYTE root[] = {
#embed "a/root.der"
};
static const BYTE ca[] = {
#embed "a/ca.der"
};
static const BYTE leaf[] = {
#embed "a/leaf.der"
};
static const BYTE otherRoot[] = {
#embed "b/root.der"
};
static const BYTE otherCa[] = {
#embed "b/ca.der"
};
static const BYTE otherLeaf[] = {
#embed "b/leaf.der"
};

enum stage {
    OPEN_ROOT = 1,
    ROOT_CONTENTS,  /* The root store is not exactly the expected root. */
    ROOT_WRITABLE,  /* A root could be added. */
    MEMORY_STORE,
    CREATE,
    CHAIN,          /* CertGetCertificateChain failed. */
    CHAIN_STATUS,   /* The good chain is not trusted: the error is dwErrorStatus. */
    CHAIN_LENGTH,
    POLICY,
    HOST,           /* The good chain is refused for its own name. */
    WRONG_HOST,     /* It is accepted for another name. */
    OTHER_CHAIN,    /* The chain of another root is trusted. */
    OTHER_POLICY,
    LIFETIME,
    ROOT_ALLOWED,   /* trustdeny.exe: there is a root store without a grant. */
    ROOT_ERROR,     /* trustdeny.exe: it fails, but not with ERROR_ACCESS_DENIED. */
    CHAIN_ALLOWED,
    CHAIN_ERROR,
};

static DECLSPEC_NORETURN void fail(enum stage stage, DWORD error)
{
    ExitProcess((DWORD)stage << 24 | (error & 0xffffff));
}

static BOOL get_chain(PCCERT_CONTEXT cert, HCERTSTORE store, PCCERT_CHAIN_CONTEXT *chain)
{
    CERT_CHAIN_PARA para = {sizeof(para), {USAGE_MATCH_TYPE_AND, {0, NULL}}};
    return CertGetCertificateChain(NULL, cert, NULL, store, &para, 0, NULL, chain);
}

static PCCERT_CONTEXT setup(HCERTSTORE *store, const BYTE *der, DWORD size, const BYTE *issuer, DWORD issuer_size,
                            const BYTE *top, DWORD top_size)
{
    PCCERT_CONTEXT cert;
    *store = CertOpenStore(CERT_STORE_PROV_MEMORY, 0, 0, 0, NULL);
    if (!*store || !CertAddEncodedCertificateToStore(*store, X509_ASN_ENCODING, issuer, issuer_size, CERT_STORE_ADD_ALWAYS, NULL) ||
        !CertAddEncodedCertificateToStore(*store, X509_ASN_ENCODING, top, top_size, CERT_STORE_ADD_ALWAYS, NULL))
        fail(MEMORY_STORE, GetLastError());
    cert = CertCreateCertificateContext(X509_ASN_ENCODING, der, size);
    if (!cert) fail(CREATE, GetLastError());
    return cert;
}

#if TRUST_DENY

static void run(void)
{
    HCERTSTORE store;
    PCCERT_CONTEXT cert = setup(&store, leaf, sizeof(leaf), ca, sizeof(ca), root, sizeof(root));
    PCCERT_CHAIN_CONTEXT chain;
    if (CertOpenSystemStoreW(0, L"ROOT")) fail(ROOT_ALLOWED, 0);
    if (GetLastError() != ERROR_ACCESS_DENIED) fail(ROOT_ERROR, GetLastError());
    if (get_chain(cert, store, &chain)) fail(CHAIN_ALLOWED, 0);
    if (GetLastError() != ERROR_ACCESS_DENIED) fail(CHAIN_ERROR, GetLastError());
    if (!CertFreeCertificateContext(cert) || !CertCloseStore(store, CERT_CLOSE_STORE_CHECK_FLAG)) fail(LIFETIME, GetLastError());
}

#else

/* dwError, or the failure to apply the policy. */
static DWORD check_host(PCCERT_CHAIN_CONTEXT chain, WCHAR *name)
{
    SSL_EXTRA_CERT_CHAIN_POLICY_PARA ssl = {{sizeof(ssl)}, AUTHTYPE_SERVER, 0, name};
    CERT_CHAIN_POLICY_PARA para = {sizeof(para), 0, &ssl};
    CERT_CHAIN_POLICY_STATUS status = {sizeof(status), 0, 0, 0, NULL};
    if (!CertVerifyCertificateChainPolicy(CERT_CHAIN_POLICY_SSL, chain, &para, &status)) fail(POLICY, GetLastError());
    return status.dwError;
}

static void run(void)
{
    HCERTSTORE roots = CertOpenSystemStoreW(0, L"ROOT"), store;
    PCCERT_CONTEXT cert, first;
    PCCERT_CHAIN_CONTEXT chain;
    DWORD error;

    if (!roots) fail(OPEN_ROOT, GetLastError());
    first = CertEnumCertificatesInStore(roots, NULL);
    if (!first || first->cbCertEncoded != sizeof(root)) fail(ROOT_CONTENTS, first ? first->cbCertEncoded : 0);
    for (DWORD i = 0; i < sizeof(root); ++i)
        if (first->pbCertEncoded[i] != root[i]) fail(ROOT_CONTENTS, i);
    if (CertEnumCertificatesInStore(roots, first)) fail(ROOT_CONTENTS, 2);
    if (CertAddEncodedCertificateToStore(roots, X509_ASN_ENCODING, otherRoot, sizeof(otherRoot), CERT_STORE_ADD_ALWAYS, NULL))
        fail(ROOT_WRITABLE, 0);

    /* The chain must outlive the store and the context it was built from. */
    cert = setup(&store, leaf, sizeof(leaf), ca, sizeof(ca), root, sizeof(root));
    if (!get_chain(cert, store, &chain)) fail(CHAIN, GetLastError());
    CertFreeCertificateContext(cert);
    CertCloseStore(store, 0);
    if (chain->TrustStatus.dwErrorStatus) fail(CHAIN_STATUS, chain->TrustStatus.dwErrorStatus);
    if (chain->cChain != 1 || chain->rgpChain[0]->cElement != 3) fail(CHAIN_LENGTH, chain->rgpChain[0]->cElement);
    if (chain->rgpChain[0]->rgpElement[0]->pCertContext->cbCertEncoded != sizeof(leaf)) fail(LIFETIME, 0);
    error = check_host(chain, (WCHAR *)L"www.example.test");
    if (error) fail(HOST, error);
    error = check_host(chain, (WCHAR *)L"other.example.test");
    if (error != (DWORD)CERT_E_CN_NO_MATCH) fail(WRONG_HOST, error);
    CertFreeCertificateChain(chain);

    /* The same names under another root, which the caller even supplies. */
    cert = setup(&store, otherLeaf, sizeof(otherLeaf), otherCa, sizeof(otherCa), otherRoot, sizeof(otherRoot));
    if (!get_chain(cert, store, &chain)) fail(CHAIN, GetLastError());
    if (!chain->TrustStatus.dwErrorStatus) fail(OTHER_CHAIN, 0);
    if (!check_host(chain, (WCHAR *)L"www.example.test")) fail(OTHER_POLICY, 0);
    CertFreeCertificateChain(chain);
    if (!CertFreeCertificateContext(cert) || !CertCloseStore(store, CERT_CLOSE_STORE_CHECK_FLAG) ||
        !CertCloseStore(roots, CERT_CLOSE_STORE_CHECK_FLAG))
        fail(LIFETIME, GetLastError());
}

#endif

void WINAPI GuestMain(void)
{
    run();
    ExitProcess(0);
}
