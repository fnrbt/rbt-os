#include "tls.h"
#include "../http/http.h"
#include <bearssl.h>
#include <string.h>
#include "roots.h"

/* Keep the upstream license with the code even in the stripped image. */
__asm__(".pushsection .rodata\n.incbin \"LICENSE.txt\"\n.byte 0\n.popsection");

static struct tls_session {
    int fd;
    tls_reader read;
    br_ssl_client_context client;
    br_x509_minimal_context verifier;
    br_sslio_context io;
    unsigned char buffer[BR_SSL_BUFSIZE_BIDI];
} sessions[HTTP_DOWNLOADS+1];

static struct tls_session *lookup(int fd) {
    for (unsigned i=0; i<sizeof sessions/sizeof *sessions; i++) {
        struct tls_session *s=sessions+i;
        if (s->read ? s->fd==fd : fd==-1) return s;
    }
    return NULL;
}

static long syscall3(long nr, long a, long b, long c) {
    __asm__ volatile("syscall" : "+a"(nr) : "D"(a), "S"(b), "d"(c)
                     : "rcx", "r11", "cc", "memory");
    return nr;
}

/* BearSSL treats a zero transport result as "try again", not EOF. A TCP FIN
 * without an authenticated TLS close_notify must not delimit an HTTP body. */
static int receive(void *ctx, unsigned char *buf, size_t n) {
    struct tls_session *s = ctx;
    long r = s->read(s->fd, buf, n);
    return r > 0 ? (int)r : -1;
}

static int transmit(void *ctx, const unsigned char *buf, size_t n) {
    long r = web_write(*(int *)ctx, buf, n);
    return r > 0 ? (int)r : -1;
}

/* Empty names disable verification in BearSSL. Its DNS matcher cannot check
 * iPAddress SANs, so do not submit IP literals to it as DNS identities. */
static int dns_name(const char *s) {
    if (!s) return 0;
    unsigned i, label = 0, nonnumeric = 0;
    for (i = 0; s[i]; ++i) {
        unsigned char c = s[i];
        if (i >= 253) return 0;
        if (c == '.') {
            if (!label || s[i-1] == '-') return 0;
            label = nonnumeric = 0;
        } else {
            if (++label > 63) return 0;
            if (c >= '0' && c <= '9') continue;
            if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') ||
                  (c == '-' && label > 1))) return 0;
            nonnumeric = 1;
        }
    }
    return nonnumeric && s[i-1] != '-';
}

static void configure(struct tls_session *s, long utc) {
    static const uint16_t suites[] = {
        BR_TLS_ECDHE_ECDSA_WITH_CHACHA20_POLY1305_SHA256,
        BR_TLS_ECDHE_RSA_WITH_CHACHA20_POLY1305_SHA256,
        BR_TLS_ECDHE_ECDSA_WITH_AES_128_GCM_SHA256,
        BR_TLS_ECDHE_RSA_WITH_AES_128_GCM_SHA256,
        BR_TLS_ECDHE_ECDSA_WITH_AES_256_GCM_SHA384,
        BR_TLS_ECDHE_RSA_WITH_AES_256_GCM_SHA384
    };
    static const br_hash_class *const hashes[] = {
        &br_sha256_vtable, &br_sha384_vtable, &br_sha512_vtable
    };
    br_ssl_engine_context *e = &s->client.eng;
    br_x509_minimal_context *x = &s->verifier;
    br_ssl_client_zero(&s->client);
    br_ssl_engine_set_versions(e, BR_TLS12, BR_TLS12);
    br_ssl_engine_add_flags(e, BR_OPT_NO_RENEGOTIATION);
    br_ssl_engine_set_suites(e, suites, sizeof suites / sizeof *suites);
    br_ssl_engine_set_default_rsavrfy(e);
    br_ssl_engine_set_default_ecdsa(e);
    br_ssl_engine_set_default_aes_gcm(e);
    br_ssl_engine_set_default_chapol(e);
    br_ssl_engine_set_prf_sha256(e, &br_tls12_sha256_prf);
    br_ssl_engine_set_prf_sha384(e, &br_tls12_sha384_prf);

    br_x509_minimal_init(x, &br_sha256_vtable, TAs, TAs_NUM);
    br_x509_minimal_set_rsa(x, br_ssl_engine_get_rsavrfy(e));
    br_x509_minimal_set_minrsa(x, 256);
    br_x509_minimal_set_ecdsa(x, br_ssl_engine_get_ec(e), br_ssl_engine_get_ecdsa(e));
    for (int id = br_sha256_ID; id <= br_sha512_ID; ++id) {
        br_ssl_engine_set_hash(e, id, hashes[id-br_sha256_ID]);
        br_x509_minimal_set_hash(x, id, hashes[id-br_sha256_ID]);
    }
    /* BearSSL uses UTC days since Jan 1, year 0, not the Unix epoch. */
    br_x509_minimal_set_time(x, utc / 86400 + 719528, utc % 86400);
    br_ssl_engine_set_x509(e, &x->vtable);
    br_ssl_engine_set_buffer(e, s->buffer, sizeof s->buffer, 1);
    br_sslio_init(&s->io, e, receive, s, transmit, &s->fd);
}

int tls_open(int fd, const char *host, tls_reader reader) {
    if (fd < 0 || !reader || lookup(fd) || !dns_name(host)) return -1;
    struct tls_session *s = lookup(-1);
    if (!s) return -1;
    long ts[2];
    if (syscall3(228, 0, (long)ts, 0) || ts[0] <= 0 || ts[0] >= 253402300800L)
        return -1; /* clock_gettime(CLOCK_REALTIME), through year 9999 */
    unsigned char seed[32];
    long n = syscall3(318, (long)seed, sizeof seed, 0); /* getrandom */
    if (n != sizeof seed) {
        memset(seed, 0, sizeof seed);
        return -1;
    }
    s->fd = fd;
    s->read = reader;
    configure(s, ts[0]);
    br_ssl_engine_inject_entropy(&s->client.eng, seed, sizeof seed);
    memset(seed, 0, sizeof seed);
    /* The same hostname drives SNI and certificate matching. Flush runs the
     * handshake through Finished, before exposing any application operations. */
    if (!br_ssl_client_reset(&s->client, host, 0) || br_sslio_flush(&s->io) < 0) {
        int err = br_ssl_engine_last_error(&s->client.eng);
        memset(s, 0, sizeof *s);
        return err ? -err : -1;
    }
    return 0;
}

long tls_write(int fd, const void *buf, long n) {
    struct tls_session *s = lookup(fd);
    if (fd < 0 || !s || n < 0) return -1;
    if (br_sslio_write_all(&s->io, buf, n) < 0 || br_sslio_flush(&s->io) < 0)
        return -1;
    return n;
}

long tls_read(int fd, void *buf, long n) {
    struct tls_session *s = lookup(fd);
    if (fd < 0 || !s || n < 0) return -1;
    int r = br_sslio_read(&s->io, buf, n);
    if (r < 0 && br_ssl_engine_last_error(&s->client.eng) == BR_ERR_OK) return 0;
    return r;
}

void tls_close(int fd) {
    struct tls_session *s = lookup(fd);
    if (fd < 0 || !s) return;
    /* Send close_notify without waiting for the peer or draining a cancelled
     * response. The HTTP caller closes the underlying socket next. */
    br_ssl_engine_context *e = &s->client.eng;
    br_ssl_engine_close(e);
    size_t n;
    unsigned char *buf;
    while ((buf = br_ssl_engine_sendrec_buf(e, &n))) {
        int r = transmit(&s->fd, buf, n);
        if (r < 0) break;
        br_ssl_engine_sendrec_ack(e, r);
    }
    memset(s, 0, sizeof *s);
}
