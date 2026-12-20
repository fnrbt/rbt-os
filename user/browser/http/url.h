/* Network URLs only. WebNet resolves IPv4 and DNS A records; reject userinfo,
 * ambiguous numeric hosts, raw IDNs and unsupported address families rather
 * than letting connection setup and origin checks parse them differently. */
struct authority {
    char host[254], origin[272];
    unsigned port;
    int secure;
};

static int valid_host(const char *s) {
    unsigned labels = 0, ipv4 = 1;
    while (*s) {
        const char *start = s;
        int numeric = 1;
        while (*s && *s != '.') {
            if (!digit(*s)) {
                if (!(*s >= 'a' && *s <= 'z') && *s != '-') return 0;
                numeric = 0;
            }
            s++;
        }
        if (s == start || s-start > 63 || *start == '-' || s[-1] == '-') return 0;
        labels++;
        if (!numeric || s-start > 3 || (s-start > 1 && *start == '0') ||
            decimal(start, s) > 255) ipv4 = 0;
        if (!*s) {
            if (numeric) return ipv4 && labels == 4;
            if (start[0] == '0' && start[1] == 'x') {
                const char *p = start+2;
                while (p < s && hex(*p) >= 0) p++;
                if (p == s) return 0;
            }
            return 1;
        }
        s++;
    }
    return 0;
}

static const char *authority(const char *s, struct authority *a) {
    if (starts(s,"https://")) a->secure = 1;
    else if (starts(s,"http://")) a->secure = 0;
    else return 0;
    s += a->secure ? 8 : 7;
    unsigned n = 0;
    while (*s && *s != '/' && *s != '?' && *s != '#' && *s != ':') {
        if (n == sizeof a->host - 1) return 0;
        a->host[n++] = lower(*s++);
    }
    a->host[n] = 0;
    if (!valid_host(a->host)) return 0;
    unsigned standard = a->secure ? 443 : 80;
    a->port = standard;
    if (*s == ':') {
        const char *p = ++s;
        while (digit(*s)) s++;
        long port = decimal(p, s);
        if (port <= 0 || port > 65535 || (*s && *s != '/' && *s != '?' && *s != '#')) return 0;
        a->port = (unsigned)port;
    }
    struct buffer b = {a->origin,0,sizeof a->origin};
    put(&b, a->secure ? "https://" : "http://");
    put(&b, a->host);
    if (a->port != standard) {
        put(&b, ":");
        char port[6], *end = port+5;
        *end = 0;
        for (unsigned x = a->port; x; x /= 10) *--end = '0'+x%10;
        put(&b, end);
    }
    return s;
}

int http_same_origin(const char *a, const char *b) {
    struct authority left, right;
    return a && b && authority(a,&left) && authority(b,&right) && same(left.origin,right.origin);
}

static int encode(struct buffer *b, const char *s, const char *end) {
    static const char digits[] = "0123456789ABCDEF";
    while (s < end) {
        unsigned char c = *s++;
        if (c < 32 || c == 127 || c == '\\') return 0;
        if (c > 126 || c == ' ' || c == '"' || c == '<' || c == '>' ||
            c == '`' || c == '{' || c == '}') {
            char v[3] = {'%',digits[c >> 4],digits[c & 15]};
            if (!add(b,v,3)) return 0;
        } else if (!add(b,s-1,1)) return 0;
    }
    return 1;
}

/* Collapse dot segments (including URL Standard percent-encoded dots), but
 * preserve empty path segments, queries and fragments byte-for-byte. */
static void normalize(struct buffer *b, unsigned root) {
    unsigned r = root, w = root;
    char *v = b->data;
    while (r < b->n) {
        unsigned start = ++r, dots = 0;
        while (r < b->n && v[r] != '/') r++;
        unsigned p = start;
        while (p < r && dots < 2) {
            if (v[p] == '.') p++;
            else if (r-p >= 3 && v[p] == '%' && v[p+1] == '2' && lower(v[p+2]) == 'e') p += 3;
            else break;
            dots++;
        }
        if (dots && p == r) {
            if (dots == 2) while (w > root && v[--w] != '/') {}
            if (r == b->n) v[w++] = '/';
        } else {
            v[w++] = '/';
            while (start < r) v[w++] = v[start++];
        }
    }
    b->n = w;
    v[w] = 0;
}

static const char *path_end(const char *s) {
    while (*s && *s != '?' && *s != '#') s++;
    return s;
}

static int resolve(const char *base, const char *ref, char *out, int redirect) {
    struct buffer b = {out,0,HTTP_URL_MAX};
    struct authority a;
    if (!ref) return HTTP_BAD_URL;
    const char *p = path_end(ref);
    const char *colon = ref;
    while (colon < p && *colon != '/' && *colon != ':') colon++;
    int absolute = *colon == ':';
    const char *from = 0;
    if (absolute) {
        ref = authority(ref,&a);
        if (!ref) return HTTP_BAD_URL;
    } else {
        if (!base || !(from = authority(base,&a))) return HTTP_BAD_URL;
        if (ref[0] == '/' && ref[1] == '/') {
            put(&b,a.secure ? "https:" : "http:");
            if (!put(&b,ref)) return HTTP_BAD_URL;
            /* The reference now has a scheme; parse before replacing its prefix. */
            const char *tail = authority(out,&a);
            if (!tail) return HTTP_BAD_URL;
            ref += (tail-out) - (a.secure ? 6 : 5);
            from = 0;
            b.n = 0;
        }
    }
    put(&b,a.origin);
    unsigned root = b.n;
    if (from && *ref != '/') {
        const char *end = path_end(from);
        if (*ref && *ref != '?' && *ref != '#') {
            while (end != from && end[-1] != '/') end--;
        }
        if (!encode(&b,from,end)) return HTTP_BAD_URL;
        if (b.n == root && !put(&b,"/")) return HTTP_BAD_URL;
    }
    p = path_end(ref);
    if (!encode(&b,ref,p)) return HTTP_BAD_URL;
    if (b.n == root && !put(&b,"/")) return HTTP_BAD_URL;
    normalize(&b,root);
    if (from && (!*ref || *ref == '#')) {
        const char *q = path_end(from);
        if (*q == '?' && !encode(&b,q,until(q,'#'))) return HTTP_BAD_URL;
    }
    if (!encode(&b,p,until(p,0))) return HTTP_BAD_URL;
    if (redirect && !*until(p,'#')) {
        const char *hash = until(base,'#');
        if (!put(&b,hash)) return HTTP_BAD_URL;
    }
    return 0;
}

int http_resolve(const char *base, const char *ref, char out[HTTP_URL_MAX]) {
    if (out == base || out == ref) {
        char tmp[HTTP_URL_MAX];
        int err = resolve(base,ref,tmp,0);
        if (!err) copy_string(out,tmp);
        return err;
    }
    return resolve(base,ref,out,0);
}
