#ifndef BROWSER_HTTP_H
#define BROWSER_HTTP_H

/* All operations run on the VM thread. Zero read means EOF; negative results
 * are failures except -EAGAIN from a nonblocking read. */
long web_open(const char *host, unsigned port);
long web_open_tls(const char *host, unsigned port);
long web_read(long fd, void *buf, unsigned n);
long web_try_read(long fd, void *buf, unsigned n);
long web_write(long fd, const void *buf, unsigned n);
void web_close(long fd);
long web_time(void); /* UTC milliseconds since 1970 */
int web_cancelled(void);

enum {
    HTTP_SAME_ORIGIN = 0, /* default for script-visible data */
    HTTP_NAVIGATE,        /* top-level document; origin may be null */
    HTTP_EMBED,           /* opaque cross-origin image, media or classic script only */
    HTTP_CORS             /* anonymous cross-origin GET with ACAO check */
};

enum {
    HTTP_BAD_URL = -1, HTTP_DENIED = -2, HTTP_NETWORK = -3, HTTP_TLS = -4,
    HTTP_PROTOCOL = -5, HTTP_TOO_LARGE = -6, HTTP_CANCELLED = -7,
    HTTP_REDIRECTS = -8, HTTP_ENCODING = -9
};

#define HTTP_URL_MAX 4096
struct http_response {
    int status;
    unsigned size; /* decoded bytes, not NUL terminated */
    char url[HTTP_URL_MAX], type[128]; /* effective URL, Content-Type */
    long length; /* decoded size if known at headers, -1 otherwise */
};

/* NUL-terminated UTF-8 inputs; resolve allows a null base for absolute URLs.
 * Both resolution and fetch return 0 on success (including HTTP error status).
 * A failed fetch invalidates any body bytes already written. */
int http_resolve(const char *base, const char *ref, char out[HTTP_URL_MAX]);
int http_same_origin(const char *a, const char *b);
int http_get(const char *url, const char *origin, unsigned flags,
             void *body, unsigned capacity, struct http_response *response);
/* First notification: final headers (data == NULL, n == 0). Subsequent
 * notifications borrow n decoded bytes until return. Return nonzero to abort.
 * Neither the callback nor network imports may reenter the fetch API. */
typedef int (*http_sink)(void *context, const struct http_response *response,
                         const void *data, unsigned n);
int http_stream(const char *url, const char *origin, unsigned flags, unsigned limit,
                struct http_response *response, http_sink sink, void *context);

/* A bounded set of progressive 2xx transfers, independent of foreground
 * queries. Each next needs positive capacity and returns 1 to resume later
 * (possibly zero bytes), 0 at EOF, negative on failure. EOF, failure and
 * cancel all release the slot and its socket. */
#define HTTP_DOWNLOADS 4
struct http_job;
struct http_job *http_download(const char *url, const char *origin, unsigned flags, unsigned limit);
int http_next(struct http_job *job, void *dst, unsigned capacity, unsigned *written);
void http_cancel(struct http_job *job);
/* document.cookie: use the authoritative document URL, never a URL supplied
 * by script. Get returns byte count excluding the NUL, or negative on error. */
int http_cookie_get(const char *url, char *out, unsigned capacity);
int http_cookie_set(const char *url, const char *value);
/* Decode one zlib stream (e.g. a WOFF table). Returns byte count or negative. */
int http_inflate(const void *src, unsigned n, void *out, unsigned capacity);
void http_reset(void); /* discard session cookies and private memory cache */

#endif
