/* Private, process-local state. Cookie scope is deliberately stricter than
 * domain cookies: no sharing across host, scheme or port, even on redirects.
 * Script access excludes HttpOnly cookies, including writes/deletion. */
#define COUNT(x) (sizeof(x)/sizeof((x)[0]))

static long http_date(const char *s) {
    /* IMF-fixdate, UTC. Ignore obsolete/unrecognized formats. */
    static const char months[] = "JanFebMarAprMayJunJulAugSepOctNovDec";
    static const int days[] = {31,28,31,30,31,30,31,31,30,31,30,31};
    if (length(s) != 29 || s[3] != ',' || s[4] != ' ' || s[7] != ' ' ||
        s[11] != ' ' || s[16] != ' ' || s[19] != ':' || s[22] != ':' || !same(s+25," GMT")) return -1;
    int d = decimal(s+5,s+7), y = decimal(s+12,s+16), mon = 0;
    int h = decimal(s+17,s+19), m = decimal(s+20,s+22), sec = decimal(s+23,s+25);
    while (mon < 12 && !equal(s+8,months+mon*3,3)) mon++;
    int leap = !(y%4) && (y%100 || !(y%400));
    if (mon == 12 || y < 1601 || d < 1 || d > days[mon]+(mon == 1 && leap) ||
        h < 0 || h >= 24 || m < 0 || m >= 60 || sec < 0 || sec >= 60) return -1;
    if (y < 1970) return 0;
    long day = (y-1970)*365 + (y-1)/4 - (y-1)/100 + (y-1)/400 - 477 + d-1;
    for (int i = 0; i < mon; i++) day += days[i]+(i == 1 && leap);
    return ((day*24+h)*60+m)*60+sec;
}

struct cookie {
    char origin[272], path[512], pair[2048];
    unsigned name, path_len;
    long expires;
    int strict, http_only;
};
static struct cookie jar[32];
static unsigned evict_cookie;

static int cookie_name(const char *s, unsigned n) {
    if (!n) return 0;
    for (unsigned i=0; i<n; i++) if (!token(s[i])) return 0;
    return 1;
}

static void set_cookie(const struct authority *a, const char *target, char *s, long now, int script) {
    char *attrs = split(s,';');
    s = trim(s);
    unsigned name = until(s,'=')-s;
    if (!s[name] || length(s) >= sizeof jar[0].pair || !cookie_name(s,name)) return;
    for (char *v=s+name+1; *v; v++) if (*v <= ' ' || *v >= 127 || *v == ',') return;
    long age = -1, expiry = -1;
    int secure = 0, domain = 0, strict = 0, none = 0, http_only = 0;
    const char *path = 0;
    while (attrs) {
        char *attr = attrs;
        attrs = split(attr,';');
        char *value = split(attr,'=');
        attr = trim(attr);
        if (value) value = trim(value);
        if (is(attr,"secure")) secure = 1;
        if (is(attr,"httponly")) http_only = 1;
        if (!value) continue;
        if (is(attr,"domain")) {
            if (!is(value+(*value == '.'),a->host)) return;
            domain = 1;
        } else if (is(attr,"path") && *value == '/') path = value;
        else if (is(attr,"max-age")) {
            long n = decimal(value+(*value == '-'),until(value,0));
            if (n >= 0) age = *value == '-' ? 0 : n;
        } else if (is(attr,"expires")) expiry = http_date(value);
        else if (is(attr,"samesite")) {
            strict = is(value,"strict");
            none = is(value,"none");
        }
    }
    if ((script && http_only) || (secure && !a->secure) || (!secure && (none || starts(s,"__secure-"))) ||
        ((starts(s,"__http-") || starts(s,"__host-http-")) && (!secure || !http_only)) ||
        (starts(s,"__host-") && (!secure || domain || !path || !same(path,"/")))) return;
    unsigned plen;
    if (path) plen = length(path);
    else {
        path = target;
        const char *end = path_end(path);
        while (end > path+1 && end[-1] != '/') end--;
        plen = end > path+1 ? (unsigned)(end-path-1) : 1;
    }
    if (plen >= sizeof jar[0].path) return;
    if (age >= 0) expiry = now + (age > 34560000 ? 34560000 : age);
    struct cookie *slot = 0;
    for (unsigned i=0; i<COUNT(jar); i++) {
        struct cookie *c = &jar[i];
        if (c->expires >= 0 && c->expires <= now) c->pair[0] = 0;
        if (!c->pair[0]) { if (!slot) slot = c; continue; }
        if (same(a->origin,c->origin) && c->name == name && equal(s,c->pair,name) &&
            c->path_len == plen && equal(path,c->path,plen)) { slot = c; break; }
    }
    if (script && slot && slot->pair[0] && slot->http_only) return;
    if (expiry >= 0 && expiry <= now) {
        if (slot) slot->pair[0] = 0;
        return;
    }
    if (!slot) slot = &jar[evict_cookie++ % COUNT(jar)];
    copy_string(slot->origin,a->origin);
    copy_string(slot->pair,s);
    copy(slot->path,path,plen);
    slot->path[plen] = 0;
    slot->path_len = plen;
    slot->name = name;
    slot->strict = strict;
    slot->http_only = http_only;
    slot->expires = expiry;
}

static int send_cookies(struct buffer *request, const char *origin, const char *target,
                        long now, int cross, int script) {
    const struct cookie *matched[COUNT(jar)];
    unsigned count = 0, plen = path_end(target)-target;
    for (unsigned i=0; i<COUNT(jar); i++) {
        struct cookie *c = &jar[i];
        unsigned n = c->path_len;
        if (!c->pair[0] || (c->expires >= 0 && c->expires <= now) || (cross && c->strict) ||
            (script && c->http_only) ||
            !same(origin,c->origin) || n > plen || !equal(target,c->path,n) ||
            (n < plen && c->path[n-1] != '/' && target[n] != '/')) continue;
        unsigned j = count++;
        while (j && matched[j-1]->path_len < n) { matched[j] = matched[j-1]; j--; }
        matched[j] = c;
    }
    for (unsigned i=0; i<count; i++) {
        if (!put(request,i ? "; " : script ? "" : "Cookie: ") || !put(request,matched[i]->pair)) return -1;
    }
    if (!script && count && !put(request,"\r\n")) return -1;
    return count != 0;
}

int http_cookie_get(const char *url, char *out, unsigned capacity) {
    struct authority a;
    char absolute[HTTP_URL_MAX];
    if (resolve(0,url,absolute,0)) return HTTP_BAD_URL;
    const char *target = authority(absolute,&a);
    if (!capacity) return HTTP_TOO_LARGE;
    out[0] = 0;
    struct buffer b = {out,0,capacity};
    if (send_cookies(&b,a.origin,target,web_time()/1000,0,1) < 0) return HTTP_TOO_LARGE;
    return (int)b.n;
}

int http_cookie_set(const char *url, const char *value) {
    struct authority a;
    char absolute[HTTP_URL_MAX], text[4097];
    if (resolve(0,url,absolute,0)) return HTTP_BAD_URL;
    if (length(value) >= sizeof text) return HTTP_TOO_LARGE;
    for (const char *p=value; *p; p++) if (*p < 32 || *p == 127) return 0;
    copy_string(text,value);
    const char *target = authority(absolute,&a);
    set_cookie(&a,target,text,web_time()/1000,1);
    return 0;
}

struct cache_control {
    long max_age, expires, date, age;
    int no_store, no_cache, explicit_control;
    char etag[256], modified[64];
};

static void directives(struct cache_control *cc, char *s) {
    cc->explicit_control = 1;
    while (s) {
        char *item = s;
        s = split(s,',');
        char *value = split(item,'=');
        item = trim(item);
        if (is(item,"no-store")) cc->no_store = 1;
        else if (is(item,"no-cache")) cc->no_cache = 1;
        else if (is(item,"max-age")) {
            if (!value || cc->max_age >= 0) { cc->no_cache = 1; continue; }
            value = trim(value);
            cc->max_age = decimal(value,until(value,0));
            if (cc->max_age < 0) cc->no_cache = 1;
        }
    }
}

/* Only uncredentialed 200s with explicit freshness or validators. Key both
 * initiator and request mode so a cached opaque embed cannot satisfy fetch. */
struct cache_entry {
    char url[HTTP_URL_MAX], origin[272], type[128];
    unsigned mode, n;
    long stored, lifetime;
    int no_cache;
    char etag[256], modified[64];
    unsigned char data[128*1024];
};
static struct cache_entry cache[8];
static unsigned evict_entry;

static struct cache_entry *lookup_cache(const char *url, const char *origin, unsigned mode) {
    unsigned n = until(url,'#')-url;
    for (unsigned i=0; i<COUNT(cache); i++) {
        struct cache_entry *e = &cache[i];
        if (e->mode == mode && same(origin,e->origin) && length(e->url) == n && equal(e->url,url,n)) return e;
    }
    return 0;
}

static void update_cache(struct cache_entry *e, const struct cache_control *cc, long now, int revalidated) {
    long date = cc->date >= 0 && cc->date < now ? cc->date : now;
    long age = now-date > cc->age ? now-date : cc->age;
    if (cc->max_age >= 0) e->lifetime = cc->max_age;
    else if (cc->expires >= 0) e->lifetime = cc->expires > date ? cc->expires-date : 0;
    else if (!revalidated) e->lifetime = 0;
    e->stored = now-age;
    if (cc->etag[0] || !revalidated) copy_string(e->etag,cc->etag);
    if (cc->modified[0] || !revalidated) copy_string(e->modified,cc->modified);
    e->no_cache = cc->no_cache || (revalidated && !cc->explicit_control && e->no_cache);
    if (cc->no_store || ((!e->lifetime || e->no_cache) && !e->etag[0] && !e->modified[0])) e->url[0] = 0;
}

static void save_cache(struct cache_entry *e, const struct cache_control *cc, long now,
                       const struct http_response *r, const char *origin, unsigned mode,
                       const void *body) {
    if (e) e->url[0] = 0;
    if (cc->no_store || r->size > sizeof cache[0].data || r->status != 200 ||
        (cc->max_age <= 0 && cc->expires <= now && !cc->etag[0] && !cc->modified[0])) return;
    if (!e) e = &cache[evict_entry++ % COUNT(cache)];
    unsigned n = until(r->url,'#')-r->url;
    copy(e->url,r->url,n);
    e->url[n] = 0;
    update_cache(e,cc,now,0);
    if (!e->url[0]) return;
    copy_string(e->origin,origin);
    copy_string(e->type,r->type);
    e->mode = mode;
    e->n = r->size;
    copy(e->data,body,r->size);
}

void http_reset(void) {
    for (unsigned i=0; i<COUNT(jar); i++) jar[i].pair[0] = 0;
    for (unsigned i=0; i<COUNT(cache); i++) cache[i].url[0] = 0;
    evict_cookie = evict_entry = 0;
}
