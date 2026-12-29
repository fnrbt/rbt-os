/*
 * rbt_paste.h — host clipboard transactions for rbt_portal_shim.c.
 *
 * Not standalone: include it from the shim after rbt_portal_parse_json_obj.
 * Guest JSON carries plain text; the host wire (user/linux/LinuxPaste.fs)
 * carries lowercase hex UTF-8. One transaction per pair of sockets. Every
 * refusal looks the same to the guest, and no text reaches it before the host's
 * terminal success.
 */
#ifndef RBT_PASTE_H
#define RBT_PASTE_H

#include <poll.h>
#include <time.h>

#define RBT_PASTE_MAX_SET     32700u /* hex plus JSON fits a 64 KiB host payload */
#define RBT_PASTE_MAX_GET     65536u
#define RBT_PASTE_POLL_MS     25
#define RBT_PASTE_DEADLINE_MS 35000

#define RBT_PASTE_MIME        "text/plain;charset=utf-8"
#define RBT_PASTE_HEX_PREFIX  "{\"mime\":\"" RBT_PASTE_MIME "\",\"hex\":\""
#define RBT_PASTE_DATA_PREFIX "{\"mime\":\"" RBT_PASTE_MIME "\",\"data\":\""
#define RBT_PASTE_PENDING     "{\"pending\":\"1\"}"
#define RBT_PASTE_SET_OK      "{\"ok\":true}"

#define RBT_PASTE_KEY_MIME      0x01u
#define RBT_PASTE_KEY_DATA      0x02u
#define RBT_PASTE_KEY_SENSITIVE 0x04u
#define RBT_PASTE_KEY_HINT      0x08u

static const char rbt_paste_digits[] = "0123456789abcdef";

typedef struct rbt_paste_set {
    char    *hex; /* room for 2 * RBT_PASTE_MAX_SET digits; NULL to only validate */
    size_t   hex_len;
    unsigned seen;
    bool     sensitive;
} rbt_paste_set_t;

static bool rbt_paste_is(const uint8_t *payload, size_t len, const char *expected) {
    return payload != NULL && len == strlen(expected) &&
           memcmp(payload, expected, len) == 0;
}

/* Strict UTF-8 without NUL: no overlongs, surrogates or values over U+10FFFF. */
static bool rbt_paste_utf8_valid(const uint8_t *s, size_t n) {
    size_t i = 0u;
    while (i < n) {
        uint8_t c = s[i++];
        uint8_t low = 0x80u;
        uint8_t high = 0xBFu;
        size_t more;
        if (c == 0u) {
            return false;
        }
        if (c < 0x80u) {
            continue;
        }
        if (c >= 0xC2u && c <= 0xDFu) {
            more = 1u;
        } else if (c >= 0xE0u && c <= 0xEFu) {
            more = 2u;
            if (c == 0xE0u) {
                low = 0xA0u;
            } else if (c == 0xEDu) {
                high = 0x9Fu;
            }
        } else if (c >= 0xF0u && c <= 0xF4u) {
            more = 3u;
            if (c == 0xF0u) {
                low = 0x90u;
            } else if (c == 0xF4u) {
                high = 0x8Fu;
            }
        } else {
            return false;
        }
        if (more > n - i) {
            return false;
        }
        for (; more > 0u; more--, i++) {
            if (s[i] < low || s[i] > high) {
                return false;
            }
            low = 0x80u;
            high = 0xBFu;
        }
    }
    return true;
}

static int rbt_paste_set_cb(const char *key, const char *val, size_t val_len,
                            void *ctx_ptr) {
    rbt_paste_set_t *set = (rbt_paste_set_t *)ctx_ptr;
    unsigned bit;
    size_t i;

    if (strcmp(key, "mime") == 0) {
        bit = RBT_PASTE_KEY_MIME;
        if (strcmp(val, "text/plain") != 0 && strcmp(val, RBT_PASTE_MIME) != 0) {
            return -1;
        }
    } else if (strcmp(key, "data") == 0) {
        bit = RBT_PASTE_KEY_DATA;
        if (val_len == 0u || val_len > RBT_PASTE_MAX_SET ||
            !rbt_paste_utf8_valid((const uint8_t *)val, val_len)) {
            return -1;
        }
        if (set->hex) {
            for (i = 0u; i < val_len; i++) {
                uint8_t c = (uint8_t)val[i];
                set->hex[2u * i] = rbt_paste_digits[c >> 4];
                set->hex[2u * i + 1u] = rbt_paste_digits[c & 0x0Fu];
            }
            set->hex_len = 2u * val_len;
        }
    } else if (strcmp(key, "sensitive") == 0) {
        bit = RBT_PASTE_KEY_SENSITIVE;
        if (strcmp(val, "0") != 0 && strcmp(val, "1") != 0) {
            return -1;
        }
        set->sensitive = set->sensitive || val[0] == '1';
    } else if (strcmp(key, "application/x-kde-passwordManagerHint") == 0) {
        bit = RBT_PASTE_KEY_HINT;
        set->sensitive = true; /* whatever the hint says */
    } else {
        return -1;
    }
    if ((set->seen & bit) != 0u) {
        return -1;
    }
    set->seen |= bit;
    return 0;
}

static bool rbt_paste_parse_set(const uint8_t *payload, size_t len,
                                rbt_paste_set_t *set) {
    const unsigned required = RBT_PASTE_KEY_MIME | RBT_PASTE_KEY_DATA;
    return rbt_portal_parse_json_obj(payload, len, RBT_PASTE_MAX_SET, true,
                                     rbt_paste_set_cb, set) == 0 &&
           (set->seen & required) == required;
}

static bool rbt_paste_valid_request(uint16_t req_type, const uint8_t *payload,
                                    size_t len) {
    rbt_paste_set_t set = {NULL, 0u, 0u, false};
    if (req_type == RBT_CTL_PORTAL_CLIPBOARD_GET) {
        return rbt_paste_is(payload, len, "{}");
    }
    return req_type == RBT_CTL_PORTAL_CLIPBOARD_SET &&
           rbt_paste_parse_set(payload, len, &set);
}

/* The transaction is over either way; -1 only if the client cannot be told. */
static int rbt_paste_deny(int client_fd) {
    return rbt_portal_send_err(client_fd, "clipboard_denied");
}

static int rbt_paste_forward_set(int client_fd, int host_fd,
                                 const uint8_t *payload, uint32_t len) {
    static const char tail[] = "\",\"sensitive\":\"0\"}";
    const size_t prefix_len = sizeof(RBT_PASTE_HEX_PREFIX) - 1u;
    const size_t tail_len = sizeof(tail) - 1u;
    rbt_paste_set_t set = {NULL, 0u, 0u, false};
    uint16_t type = 0u;
    uint8_t *reply = NULL;
    uint32_t reply_len = 0u;
    size_t body_len;
    bool ok;
    int rc;
    char *body = (char *)malloc(prefix_len + 2u * RBT_PASTE_MAX_SET + tail_len);

    if (!body) {
        return rbt_paste_deny(client_fd);
    }
    set.hex = body + prefix_len;
    if (!rbt_paste_parse_set(payload, len, &set)) {
        free(body);
        return rbt_paste_deny(client_fd);
    }
    memcpy(body, RBT_PASTE_HEX_PREFIX, prefix_len);
    memcpy(set.hex + set.hex_len, tail, tail_len);
    body_len = prefix_len + set.hex_len + tail_len;
    if (set.sensitive) {
        body[body_len - 3u] = '1';
    }
    rc = rbt_portal_send_frame(host_fd, RBT_CTL_PORTAL_CLIPBOARD_SET, body,
                               (uint32_t)body_len);
    free(body);
    if (rc != 0) {
        return -1;
    }

    rc = rbt_portal_recv_frame(host_fd, &type, &reply, &reply_len);
    if (rc == RBT_PORTAL_RECV_IO) {
        return -1;
    }
    ok = rc == 0 && type == RBT_CTL_RESP_OK &&
         rbt_paste_is(reply, reply_len, RBT_PASTE_SET_OK);
    free(reply);
    if (!ok) {
        return rbt_paste_deny(client_fd);
    }
    return rbt_portal_send_frame(client_fd, RBT_CTL_RESP_OK, RBT_PASTE_SET_OK,
                                 (uint32_t)(sizeof(RBT_PASTE_SET_OK) - 1u));
}

static int rbt_paste_hex_value(uint8_t c) {
    if (c >= '0' && c <= '9') {
        return c - '0';
    }
    return (c >= 'a' && c <= 'f') ? c - 'a' + 10 : -1;
}

/* Decode a terminal GET reply in place; returns the text length, 0 if invalid. */
static size_t rbt_paste_decode_reply(uint8_t *payload, size_t len) {
    const size_t prefix_len = sizeof(RBT_PASTE_HEX_PREFIX) - 1u;
    const uint8_t *hex;
    size_t n;
    size_t i;

    if (!payload || len < prefix_len + 2u ||
        memcmp(payload, RBT_PASTE_HEX_PREFIX, prefix_len) != 0 ||
        memcmp(payload + len - 2u, "\"}", 2u) != 0) {
        return 0u;
    }
    hex = payload + prefix_len;
    n = len - prefix_len - 2u;
    if (n % 2u != 0u || n / 2u > RBT_PASTE_MAX_GET) {
        return 0u;
    }
    n /= 2u;
    for (i = 0u; i < n; i++) {
        int hi = rbt_paste_hex_value(hex[2u * i]);
        int lo = rbt_paste_hex_value(hex[2u * i + 1u]);
        if (hi < 0 || lo < 0) {
            return 0u;
        }
        payload[i] = (uint8_t)(hi * 16 + lo);
    }
    return rbt_paste_utf8_valid(payload, n) ? n : 0u;
}

static int rbt_paste_deliver(int client_fd, const uint8_t *text, size_t n) {
    size_t pos = sizeof(RBT_PASTE_DATA_PREFIX) - 1u;
    size_t i;
    int rc;
    /* At worst every byte becomes \u00xx, still well under RBT_CTL_MAX_PAYLOAD. */
    char *out = (char *)malloc(pos + 6u * n + 2u);

    if (!out) {
        return rbt_paste_deny(client_fd);
    }
    memcpy(out, RBT_PASTE_DATA_PREFIX, pos);
    for (i = 0u; i < n; i++) {
        uint8_t c = text[i];
        if (c >= 0x20u && c != '"' && c != '\\') {
            out[pos++] = (char)c;
            continue;
        }
        out[pos++] = '\\';
        switch (c) {
        case '"':
        case '\\': out[pos++] = (char)c; break;
        case '\n': out[pos++] = 'n'; break;
        case '\r': out[pos++] = 'r'; break;
        case '\t': out[pos++] = 't'; break;
        default:
            memcpy(out + pos, "u00", 3u);
            out[pos + 3u] = rbt_paste_digits[c >> 4];
            out[pos + 4u] = rbt_paste_digits[c & 0x0Fu];
            pos += 5u;
            break;
        }
    }
    memcpy(out + pos, "\"}", 2u);
    rc = rbt_portal_send_frame(client_fd, RBT_CTL_RESP_OK, out, (uint32_t)(pos + 2u));
    free(out);
    return rc;
}

static int64_t rbt_paste_now_ms(void) {
    struct timespec ts;
    if (clock_gettime(CLOCK_MONOTONIC, &ts) != 0) {
        return -1;
    }
    return (int64_t)ts.tv_sec * 1000 + ts.tv_nsec / 1000000;
}

/*
 * Returning before the host resolves the request makes the caller close host_fd,
 * which cancels it. The client has nothing to say meanwhile, so any readiness on
 * its socket (EOF, error or stray bytes) ends the transaction.
 */
static int rbt_paste_forward_get(int client_fd, int host_fd) {
    const int64_t start = rbt_paste_now_ms();
    const char *body = "{}";
    bool started = false;

    if (start < 0) {
        return rbt_paste_deny(client_fd);
    }
    for (;;) {
        struct pollfd client = {client_fd, POLLIN, 0};
        uint16_t type = 0u;
        uint8_t *reply = NULL;
        uint32_t reply_len = 0u;
        size_t n;
        int64_t now;
        int rc;

        if (rbt_portal_send_frame(host_fd, RBT_CTL_PORTAL_CLIPBOARD_GET, body,
                                  (uint32_t)strlen(body)) != 0) {
            return -1;
        }
        rc = rbt_portal_recv_frame(host_fd, &type, &reply, &reply_len);
        if (rc == RBT_PORTAL_RECV_IO) {
            return -1;
        }
        if (rc != 0 || type != RBT_CTL_RESP_OK) {
            free(reply);
            return rbt_paste_deny(client_fd);
        }
        if (!rbt_paste_is(reply, reply_len, RBT_PASTE_PENDING)) {
            /* Text may only answer a poll, never the opening request. */
            n = started ? rbt_paste_decode_reply(reply, reply_len) : 0u;
            rc = n > 0u ? rbt_paste_deliver(client_fd, reply, n)
                        : rbt_paste_deny(client_fd);
            free(reply);
            return rc;
        }
        free(reply);

        now = rbt_paste_now_ms();
        if (now < 0 || now - start >= RBT_PASTE_DEADLINE_MS) {
            return rbt_paste_deny(client_fd);
        }
        rc = poll(&client, 1, RBT_PASTE_POLL_MS);
        if (rc > 0 || (rc < 0 && errno != EINTR)) {
            return -1;
        }
        started = true;
        body = "{\"op\":\"poll\"}";
    }
}

/*
 * Run the clipboard transaction for an already-read GET or SET frame. Returns 0
 * once the client has its answer (including a refusal), -1 on I/O failure or
 * client disconnect. The caller frees payload and closes both sockets.
 */
static int rbt_paste_forward(int client_fd, int host_fd, uint16_t req_type,
                             const uint8_t *payload, uint32_t len) {
    /* A silent peer must not hold the transaction open. */
    if (rbt_portal_set_timeouts(client_fd) != 0 ||
        rbt_portal_set_timeouts(host_fd) != 0) {
        return -1;
    }
    if (req_type == RBT_CTL_PORTAL_CLIPBOARD_SET) {
        return rbt_paste_forward_set(client_fd, host_fd, payload, len);
    }
    if (!rbt_paste_valid_request(req_type, payload, len)) {
        return rbt_paste_deny(client_fd);
    }
    return rbt_paste_forward_get(client_fd, host_fd);
}

#endif /* RBT_PASTE_H */
