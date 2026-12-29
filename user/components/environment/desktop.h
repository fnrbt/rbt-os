/* RBT Notes, the desktop of an environment with a Window. Included by init.c
 * after its helpers. One page of text is edited in a fixed 960x600 surface and,
 * with a private block, stored after each batch of edits. */

/* Graphics.Request, EnvWindow.Response, and the rest of ScopedBlock. */
enum { DESK_OPEN = 1, DESK_PRESENT = 3, DESK_DESTROY = 4 };
enum { DESK_REPLY = 1, DESK_EVENT = 2 };
enum { DESK_BLOCK_WRITE = 3, DESK_BLOCK_FLUSH = 4 };
enum { DESK_BLOCK_DONE = 3, DESK_BLOCK_FAILED = 4 };
#define DESK_EVENT_WORDS 11 /* byte length, then the event */

/* Compositor events; see lib/protocols/comp_proto.fs. */
#define DESK_CONFIGURE 0x0440
#define DESK_CONFIGURE_HASH 0xDFEC9FE5U
#define DESK_CLOSE 0x0441
#define DESK_CLOSE_HASH 0xAFE7F8FBU
#define DESK_FOCUS 0x0442
#define DESK_FOCUS_HASH 0x4BF92C2DU
#define DESK_KEY 0x0443
#define DESK_KEY_HASH 0xABDECB90U
#define DESK_MAX_EXTENT 16383

/* HID modifiers in a key event, left and right. */
#define DESK_CTRL 0x11
#define DESK_SHIFT 0x22
#define DESK_COMMAND 0xDD /* any modifier besides Shift */

/* Surface: opaque and decorated, not resizable. */
#define DESK_WIDTH 960
#define DESK_HEIGHT 600
#define DESK_FLAGS 3

/* Text grid. Glyphs are 5x7 cells at twice the size. */
#define DESK_TEXT_X 96
#define DESK_TEXT_Y 98
#define DESK_ADVANCE 12
#define DESK_LINE 24
#define DESK_COLUMNS 68
#define DESK_ROWS 18
#define DESK_TEXT_MAX 896

/* Stored page: "RBTNOTE1", u32 length, u32 FNV-1a of the text, the text, zeros. */
#define DESK_MAGIC_LOW 0x4E544252U
#define DESK_MAGIC_HIGH 0x3145544FU
#define DESK_PAGE_HEADER 16

/* Only the states from READY on may write to the block. */
enum { DESK_DETACHED, DESK_FOREIGN, DESK_UNREADABLE, DESK_READY, DESK_SAVED, DESK_UNSAVED };
static const u8 desk_status[][32] = {
    [DESK_DETACHED] = "No private storage",
    [DESK_FOREIGN] = "Not saved: storage in use",
    [DESK_UNREADABLE] = "Not saved: storage unreadable",
    [DESK_READY] = "Private storage ready",
    [DESK_SAVED] = "Saved to private storage",
    [DESK_UNSAVED] = "Not saved: storage error",
};
static const u32 desk_status_color[] = {
    [DESK_DETACHED] = 0xFF9AA9B8, [DESK_FOREIGN] = 0xFFF2B35E, [DESK_UNREADABLE] = 0xFFF2B35E,
    [DESK_READY] = 0xFF8EC5FF, [DESK_SAVED] = 0xFF7BD8A4, [DESK_UNSAVED] = 0xFFFF8A7A,
};

#define DESK_HEADER 0xFF1D2B3A
#define DESK_ACCENT 0xFF3FA7A0
#define DESK_BACK 0xFFE4EAEF
#define DESK_EDGE 0xFFC3CED8
#define DESK_PAPER 0xFFFFFFFF
#define DESK_RULE 0xFFDDE7F0
#define DESK_MARGIN 0xFFF0B4AE
#define DESK_INK 0xFF1F2D3A
#define DESK_MUTED 0xFF66778A
#define DESK_WARNING 0xFFB3402E

/* ASCII 32 to 126: seven rows each, bit 4 leftmost. */
static const u8 desk_font[95][7] = {
    { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 }, /* space */
    { 0x04, 0x04, 0x04, 0x04, 0x04, 0x00, 0x04 }, /* ! */
    { 0x0A, 0x0A, 0x0A, 0x00, 0x00, 0x00, 0x00 }, /* " */
    { 0x0A, 0x0A, 0x1F, 0x0A, 0x1F, 0x0A, 0x0A }, /* # */
    { 0x04, 0x0F, 0x14, 0x0E, 0x05, 0x1E, 0x04 }, /* $ */
    { 0x18, 0x19, 0x02, 0x04, 0x08, 0x13, 0x03 }, /* % */
    { 0x0C, 0x12, 0x14, 0x08, 0x15, 0x12, 0x0D }, /* & */
    { 0x04, 0x04, 0x08, 0x00, 0x00, 0x00, 0x00 }, /* ' */
    { 0x02, 0x04, 0x08, 0x08, 0x08, 0x04, 0x02 }, /* ( */
    { 0x08, 0x04, 0x02, 0x02, 0x02, 0x04, 0x08 }, /* ) */
    { 0x00, 0x04, 0x15, 0x0E, 0x15, 0x04, 0x00 }, /* * */
    { 0x00, 0x04, 0x04, 0x1F, 0x04, 0x04, 0x00 }, /* + */
    { 0x00, 0x00, 0x00, 0x00, 0x0C, 0x04, 0x08 }, /* , */
    { 0x00, 0x00, 0x00, 0x1F, 0x00, 0x00, 0x00 }, /* - */
    { 0x00, 0x00, 0x00, 0x00, 0x00, 0x0C, 0x0C }, /* . */
    { 0x00, 0x01, 0x02, 0x04, 0x08, 0x10, 0x00 }, /* / */
    { 0x0E, 0x11, 0x13, 0x15, 0x19, 0x11, 0x0E }, /* 0 */
    { 0x04, 0x0C, 0x04, 0x04, 0x04, 0x04, 0x0E }, /* 1 */
    { 0x0E, 0x11, 0x01, 0x02, 0x04, 0x08, 0x1F }, /* 2 */
    { 0x1F, 0x02, 0x04, 0x02, 0x01, 0x11, 0x0E }, /* 3 */
    { 0x02, 0x06, 0x0A, 0x12, 0x1F, 0x02, 0x02 }, /* 4 */
    { 0x1F, 0x10, 0x1E, 0x01, 0x01, 0x11, 0x0E }, /* 5 */
    { 0x06, 0x08, 0x10, 0x1E, 0x11, 0x11, 0x0E }, /* 6 */
    { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x08, 0x08 }, /* 7 */
    { 0x0E, 0x11, 0x11, 0x0E, 0x11, 0x11, 0x0E }, /* 8 */
    { 0x0E, 0x11, 0x11, 0x0F, 0x01, 0x02, 0x0C }, /* 9 */
    { 0x00, 0x0C, 0x0C, 0x00, 0x0C, 0x0C, 0x00 }, /* : */
    { 0x00, 0x0C, 0x0C, 0x00, 0x0C, 0x04, 0x08 }, /* ; */
    { 0x02, 0x04, 0x08, 0x10, 0x08, 0x04, 0x02 }, /* < */
    { 0x00, 0x00, 0x1F, 0x00, 0x1F, 0x00, 0x00 }, /* = */
    { 0x08, 0x04, 0x02, 0x01, 0x02, 0x04, 0x08 }, /* > */
    { 0x0E, 0x11, 0x01, 0x02, 0x04, 0x00, 0x04 }, /* ? */
    { 0x0E, 0x11, 0x01, 0x0D, 0x15, 0x15, 0x0E }, /* @ */
    { 0x0E, 0x11, 0x11, 0x11, 0x1F, 0x11, 0x11 }, /* A */
    { 0x1E, 0x11, 0x11, 0x1E, 0x11, 0x11, 0x1E }, /* B */
    { 0x0E, 0x11, 0x10, 0x10, 0x10, 0x11, 0x0E }, /* C */
    { 0x1C, 0x12, 0x11, 0x11, 0x11, 0x12, 0x1C }, /* D */
    { 0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x1F }, /* E */
    { 0x1F, 0x10, 0x10, 0x1E, 0x10, 0x10, 0x10 }, /* F */
    { 0x0E, 0x11, 0x10, 0x17, 0x11, 0x11, 0x0F }, /* G */
    { 0x11, 0x11, 0x11, 0x1F, 0x11, 0x11, 0x11 }, /* H */
    { 0x0E, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E }, /* I */
    { 0x07, 0x02, 0x02, 0x02, 0x02, 0x12, 0x0C }, /* J */
    { 0x11, 0x12, 0x14, 0x18, 0x14, 0x12, 0x11 }, /* K */
    { 0x10, 0x10, 0x10, 0x10, 0x10, 0x10, 0x1F }, /* L */
    { 0x11, 0x1B, 0x15, 0x15, 0x11, 0x11, 0x11 }, /* M */
    { 0x11, 0x11, 0x19, 0x15, 0x13, 0x11, 0x11 }, /* N */
    { 0x0E, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E }, /* O */
    { 0x1E, 0x11, 0x11, 0x1E, 0x10, 0x10, 0x10 }, /* P */
    { 0x0E, 0x11, 0x11, 0x11, 0x15, 0x12, 0x0D }, /* Q */
    { 0x1E, 0x11, 0x11, 0x1E, 0x14, 0x12, 0x11 }, /* R */
    { 0x0F, 0x10, 0x10, 0x0E, 0x01, 0x01, 0x1E }, /* S */
    { 0x1F, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04 }, /* T */
    { 0x11, 0x11, 0x11, 0x11, 0x11, 0x11, 0x0E }, /* U */
    { 0x11, 0x11, 0x11, 0x11, 0x11, 0x0A, 0x04 }, /* V */
    { 0x11, 0x11, 0x11, 0x15, 0x15, 0x15, 0x0A }, /* W */
    { 0x11, 0x11, 0x0A, 0x04, 0x0A, 0x11, 0x11 }, /* X */
    { 0x11, 0x11, 0x11, 0x0A, 0x04, 0x04, 0x04 }, /* Y */
    { 0x1F, 0x01, 0x02, 0x04, 0x08, 0x10, 0x1F }, /* Z */
    { 0x0E, 0x08, 0x08, 0x08, 0x08, 0x08, 0x0E }, /* [ */
    { 0x00, 0x10, 0x08, 0x04, 0x02, 0x01, 0x00 }, /* backslash */
    { 0x0E, 0x02, 0x02, 0x02, 0x02, 0x02, 0x0E }, /* ] */
    { 0x04, 0x0A, 0x11, 0x00, 0x00, 0x00, 0x00 }, /* ^ */
    { 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x1F }, /* _ */
    { 0x08, 0x04, 0x02, 0x00, 0x00, 0x00, 0x00 }, /* ` */
    { 0x00, 0x00, 0x0E, 0x01, 0x0F, 0x11, 0x0F }, /* a */
    { 0x10, 0x10, 0x16, 0x19, 0x11, 0x11, 0x1E }, /* b */
    { 0x00, 0x00, 0x0E, 0x10, 0x10, 0x11, 0x0E }, /* c */
    { 0x01, 0x01, 0x0D, 0x13, 0x11, 0x11, 0x0F }, /* d */
    { 0x00, 0x00, 0x0E, 0x11, 0x1F, 0x10, 0x0E }, /* e */
    { 0x06, 0x09, 0x08, 0x1C, 0x08, 0x08, 0x08 }, /* f */
    { 0x00, 0x0F, 0x11, 0x11, 0x0F, 0x01, 0x0E }, /* g */
    { 0x10, 0x10, 0x16, 0x19, 0x11, 0x11, 0x11 }, /* h */
    { 0x04, 0x00, 0x0C, 0x04, 0x04, 0x04, 0x0E }, /* i */
    { 0x02, 0x00, 0x06, 0x02, 0x02, 0x12, 0x0C }, /* j */
    { 0x10, 0x10, 0x12, 0x14, 0x18, 0x14, 0x12 }, /* k */
    { 0x0C, 0x04, 0x04, 0x04, 0x04, 0x04, 0x0E }, /* l */
    { 0x00, 0x00, 0x1A, 0x15, 0x15, 0x11, 0x11 }, /* m */
    { 0x00, 0x00, 0x16, 0x19, 0x11, 0x11, 0x11 }, /* n */
    { 0x00, 0x00, 0x0E, 0x11, 0x11, 0x11, 0x0E }, /* o */
    { 0x00, 0x00, 0x1E, 0x11, 0x1E, 0x10, 0x10 }, /* p */
    { 0x00, 0x00, 0x0D, 0x13, 0x0F, 0x01, 0x01 }, /* q */
    { 0x00, 0x00, 0x16, 0x19, 0x10, 0x10, 0x10 }, /* r */
    { 0x00, 0x00, 0x0E, 0x10, 0x0E, 0x01, 0x1E }, /* s */
    { 0x08, 0x08, 0x1C, 0x08, 0x08, 0x09, 0x06 }, /* t */
    { 0x00, 0x00, 0x11, 0x11, 0x11, 0x13, 0x0D }, /* u */
    { 0x00, 0x00, 0x11, 0x11, 0x11, 0x0A, 0x04 }, /* v */
    { 0x00, 0x00, 0x11, 0x11, 0x15, 0x15, 0x0A }, /* w */
    { 0x00, 0x00, 0x11, 0x0A, 0x04, 0x0A, 0x11 }, /* x */
    { 0x00, 0x00, 0x11, 0x11, 0x0F, 0x01, 0x0E }, /* y */
    { 0x00, 0x00, 0x1F, 0x02, 0x04, 0x08, 0x1F }, /* z */
    { 0x02, 0x04, 0x04, 0x08, 0x04, 0x04, 0x02 }, /* { */
    { 0x04, 0x04, 0x04, 0x04, 0x04, 0x04, 0x04 }, /* | */
    { 0x08, 0x04, 0x04, 0x02, 0x04, 0x04, 0x08 }, /* } */
    { 0x00, 0x00, 0x08, 0x15, 0x02, 0x00, 0x00 }, /* ~ */
};

/* US layout by evdev code, 0 to 57, then the keypad from 71. */
static const u8 desk_plain[] =
    "\0\0" "1234567890-=" "\0\0" "qwertyuiop[]" "\0\0" "asdfghjkl;'`" "\0" "\\" "zxcvbnm,./" "\0\0\0" " ";
static const u8 desk_shifted[] =
    "\0\0" "!@#$%^&*()_+" "\0\0" "QWERTYUIOP{}" "\0\0" "ASDFGHJKL:\"~" "\0" "|" "ZXCVBNM<>?" "\0\0\0" " ";
static const u8 desk_keypad[] = "789-456+1230.";
#define DESK_KEYS 58
#define DESK_KEYPAD 71
#define DESK_KEYPAD_KEYS 13

struct desk {
    struct link window;
    struct link block;
    u32 storage;
    int sid;     /* -1 until Open is answered */
    int early;   /* surface named by events before that, or -1 */
    int serial;  /* -1 until configured */
    int waiting; /* for a reply */
    int reply;
    int focused, closing, caps, confirm, full;
    int changed; /* text not yet offered to storage */
    int redraw;
    u32 length, caret;
    u8 text[DESK_TEXT_MAX];
};

struct desk_spot { u32 row, column; };

/* ---- text ---------------------------------------------------------------- */

/* Move to the next row if character i does not fit in this one. A newline takes
 * no cell, so a full row that ends in one is not followed by an empty row. */
static void desk_wrap(const struct desk *d, u32 i, struct desk_spot *spot) {
    if (spot->column < DESK_COLUMNS || (i < d->length && d->text[i] == '\n')) return;
    spot->row++;
    spot->column = 0;
}

static void desk_step(const struct desk *d, u32 i, struct desk_spot *spot) {
    if (d->text[i] == '\n') {
        spot->row++;
        spot->column = 0;
    } else spot->column++;
}

static struct desk_spot desk_locate(const struct desk *d, u32 index) {
    struct desk_spot spot = { 0, 0 };
    for (u32 i = 0;; i++) {
        desk_wrap(d, i, &spot);
        if (i >= index) return spot;
        desk_step(d, i, &spot);
    }
}

/* Last index in this row at or before the column; the end if there is no such row. */
static u32 desk_seek(const struct desk *d, u32 row, u32 column) {
    struct desk_spot spot = { 0, 0 };
    u32 found = d->length;
    for (u32 i = 0; i <= d->length; i++) {
        desk_wrap(d, i, &spot);
        if (spot.row > row) break;
        if (spot.row == row && spot.column <= column) found = i;
        if (i < d->length) desk_step(d, i, &spot);
    }
    return found;
}

static void desk_edited(struct desk *d) {
    d->changed = 1;
    d->redraw = 1;
    d->full = 0;
}

static void desk_insert(struct desk *d, u8 c) {
    if (d->length == DESK_TEXT_MAX) {
        d->full = 1;
        d->redraw = 1;
        return;
    }
    for (u32 i = d->length; i > d->caret; i--) d->text[i] = d->text[i - 1];
    d->text[d->caret++] = c;
    d->length++;
    desk_edited(d);
}

/* Remove the character after the caret. */
static void desk_remove(struct desk *d) {
    if (d->caret >= d->length) return;
    d->length--;
    for (u32 i = d->caret; i < d->length; i++) d->text[i] = d->text[i + 1];
    desk_edited(d);
}

static u32 desk_hash(const struct desk *d) {
    u32 hash = 2166136261U;
    for (u32 i = 0; i < d->length; i++) hash = (hash ^ d->text[i]) * 16777619U;
    return hash;
}

/* ---- keyboard ------------------------------------------------------------ */

static u8 desk_character(const struct desk *d, u32 code, u32 modifiers) {
    if (code < DESK_KEYS) {
        u8 plain = desk_plain[code];
        int shift = (modifiers & DESK_SHIFT) != 0;
        if (d->caps && plain >= 'a' && plain <= 'z') shift = !shift;
        return shift ? desk_shifted[code] : plain;
    }
    if (code >= DESK_KEYPAD && code < DESK_KEYPAD + DESK_KEYPAD_KEYS) return desk_keypad[code - DESK_KEYPAD];
    return code == 55 ? '*' : code == 98 ? '/' : 0;
}

/* value is 1 for a press and 2 for a repeat. */
static void desk_key(struct desk *d, u32 code, u32 value, u32 modifiers) {
    if (code == 29 || code == 42 || code == 54 || code == 56 ||
        code == 97 || code == 100 || code == 125 || code == 126) return; /* modifiers */
    if (code == 58) {
        if (value == 1) d->caps = !d->caps;
        return;
    }
    int enter = code == 28 || code == 96;
    if (d->confirm) {
        /* Only a new press answers; Ctrl+L may still be repeating. */
        if (value != 1) return;
        d->confirm = 0;
        d->redraw = 1;
        if (enter) {
            d->length = 0;
            d->caret = 0;
            desk_edited(d);
        }
        return;
    }
    if (modifiers & DESK_COMMAND) {
        if (code == 38 && value == 1 && (modifiers & DESK_COMMAND & ~DESK_CTRL) == 0 && d->length != 0) {
            d->confirm = 1;
            d->redraw = 1;
        }
        return;
    }
    struct desk_spot spot = desk_locate(d, d->caret);
    u32 caret = d->caret;
    if (enter) desk_insert(d, '\n');
    else if (code == 15) { /* Tab */
        for (u32 i = 0; i < 4; i++) desk_insert(d, ' ');
    } else if (code == 14) { /* Backspace */
        if (caret == 0) return;
        d->caret--;
        desk_remove(d);
    } else if (code == 111) desk_remove(d);
    else if (code == 105 || code == 106 || code == 103 || code == 108 || code == 102 || code == 107) {
        if (code == 105) caret -= caret != 0;                                   /* Left */
        else if (code == 106) caret += caret < d->length;                       /* Right */
        else if (code == 103) caret = spot.row == 0 ? 0 : desk_seek(d, spot.row - 1, spot.column);
        else if (code == 108) caret = desk_seek(d, spot.row + 1, spot.column);  /* Down */
        else caret = desk_seek(d, spot.row, code == 102 ? 0 : DESK_COLUMNS);    /* Home, End */
        d->caret = caret;
        d->redraw = 1;
    } else {
        u8 c = desk_character(d, code, modifiers);
        if (c != 0) desk_insert(d, c);
    }
}

/* ---- window messages ------------------------------------------------------ */

static int desk_is_event(const u32 *event, u32 length, u32 kind, u32 size, u32 hash) {
    return length == size && event[0] == (kind | size << 16) && event[1] == hash;
}

/* Events that this program does not use, or that do not fit it, are ignored. */
static void desk_event(struct desk *d, const u32 *event, u32 length) {
    int configure = desk_is_event(event, length, DESK_CONFIGURE, 40, DESK_CONFIGURE_HASH);
    int close = desk_is_event(event, length, DESK_CLOSE, 24, DESK_CLOSE_HASH);
    int focus = desk_is_event(event, length, DESK_FOCUS, 24, DESK_FOCUS_HASH);
    int key = desk_is_event(event, length, DESK_KEY, 32, DESK_KEY_HASH);
    if (!configure && !close && !focus && !key) return;
    int sid = (int)event[2];
    if (sid < 0) return;
    if (d->sid < 0) {
        /* Open's reply must confirm the surface. */
        require(d->early < 0 || d->early == sid, EXIT_WINDOW);
        d->early = sid;
    } else if (sid != d->sid) return;

    if (configure) {
        /* The buffer of a window that is not resizable keeps the size it was
         * opened with. W and H can be a different viewport that it is shown in. */
        int width = (int)event[3], height = (int)event[6], serial = (int)event[7];
        if (width < 1 || width > DESK_MAX_EXTENT || height < 1 || height > DESK_MAX_EXTENT ||
            serial < 0 || serial < d->serial) return;
        d->serial = serial;
        d->focused = (event[8] & 1) != 0;
        d->redraw = 1;
    } else if (close) d->closing = 1;
    else if (focus) {
        if (event[3] > 1) return;
        d->focused = (int)event[3];
        d->confirm = 0;
        d->redraw = 1;
    } else if (event[3] >= 1 && event[3] <= 0xFFFF && (event[6] == 1 || event[6] == 2))
        desk_key(d, event[3], event[6], event[7]);
}

/* Take one message from the window: an event, or the reply being waited for. */
static void desk_take(struct desk *d) {
    struct message message;
    receive(&d->window, &message);
    if (is(&message, DESK_EVENT, DESK_EVENT_WORDS)) {
        require(message.payload[0] >= 8 && message.payload[0] <= (DESK_EVENT_WORDS - 1) * 4, EXIT_WINDOW);
        desk_event(d, message.payload + 1, message.payload[0]);
        return;
    }
    require(is(&message, DESK_REPLY, 1) && d->waiting, EXIT_WINDOW);
    d->reply = (int)message.payload[0];
    d->waiting = 0;
}

static int desk_answer(struct desk *d) {
    d->waiting = 1;
    while (d->waiting) desk_take(d);
    return d->reply;
}

static int desk_pending(const struct desk *d) {
    return load(d->window.base + PEER_HEAD) != d->window.tail;
}

/* Wait until the peer has taken every message, so the buffer may be changed. */
static void desk_drain(const struct link *link) {
    for (;;) {
        u32 closed = load(link->base + STATUS);
        if (load(link->base + PEER_TAIL) == link->head) return;
        require(!closed, EXIT_CLOSED);
        __builtin_ia32_pause();
    }
}

/* ---- storage ------------------------------------------------------------- */

/* Whether a request succeeded that is answered with Done or Failed. */
static int desk_done(struct link *block) {
    struct message message;
    receive(block, &message);
    if (is(&message, DESK_BLOCK_DONE, 0)) return 1;
    require(is(&message, DESK_BLOCK_FAILED, 1), EXIT_BLOCK);
    return 0;
}

/* Take the text from a stored page. Any difference from the format, in any
 * byte, makes the page someone else's. */
static u32 desk_parse(struct desk *d, const u8 *page) {
    const u32 *header = (const u32 *)page;
    u32 used = 0;
    for (u32 i = 0; i < BLOCK_BYTES / 4; i++) used |= header[i];
    if (used == 0) return DESK_READY;
    u32 length = header[2];
    if (header[0] != DESK_MAGIC_LOW || header[1] != DESK_MAGIC_HIGH || length > DESK_TEXT_MAX) return DESK_FOREIGN;
    for (u32 i = 0; i < length; i++) {
        u8 c = page[DESK_PAGE_HEADER + i];
        if (c != '\n' && (c < 32 || c > 126)) return DESK_FOREIGN;
        d->text[i] = c;
    }
    for (u32 i = DESK_PAGE_HEADER + length; i < BLOCK_BYTES; i++)
        if (page[i] != 0) return DESK_FOREIGN;
    d->length = length;
    if (desk_hash(d) == header[3]) return DESK_SAVED;
    d->length = 0;
    return DESK_FOREIGN;
}

/* Nothing is written unless the view is one block, blank or a note. */
static void desk_load(struct desk *d) {
    struct message message;
    d->storage = DESK_UNREADABLE;
    send(&d->block, BLOCK_CAPACITY);
    receive(&d->block, &message);
    if (is(&message, DESK_BLOCK_FAILED, 1)) return;
    require(is(&message, BLOCK_SIZE, 1) && (int)message.payload[0] > 0, EXIT_BLOCK);
    if (message.payload[0] != 1) {
        d->storage = DESK_FOREIGN;
        return;
    }
    send_word(&d->block, BLOCK_READ, 0);
    peek(&d->block, &message);
    if (message.tag == TAG_SHARED) {
        require(is(&message, BLOCK_DATA, 0) && message.shared == BLOCK_BYTES, EXIT_BLOCK);
        d->storage = desk_parse(d, (const u8 *)(d->block.data + DATA_INBOUND));
        d->caret = d->length;
    } else require(message.tag == TAG_PLAIN && is(&message, DESK_BLOCK_FAILED, 1), EXIT_BLOCK);
    acknowledge(&d->block);
}

static void desk_save(struct desk *d) {
    d->changed = 0;
    if (d->storage < DESK_READY) return;
    /* Built in place, as a page would not fit on the stack. */
    desk_drain(&d->block);
    u8 *page = (u8 *)d->block.data;
    u32 *header = (u32 *)page;
    for (u32 i = 0; i < BLOCK_BYTES / 4; i++) header[i] = 0;
    header[0] = DESK_MAGIC_LOW;
    header[1] = DESK_MAGIC_HIGH;
    header[2] = d->length;
    header[3] = desk_hash(d);
    for (u32 i = 0; i < d->length; i++) page[DESK_PAGE_HEADER + i] = d->text[i];
    u32 index = 0;
    send_shared(&d->block, DESK_BLOCK_WRITE, &index, 1, page, BLOCK_BYTES);
    int saved = desk_done(&d->block);
    if (saved) {
        send(&d->block, DESK_BLOCK_FLUSH);
        saved = desk_done(&d->block);
    }
    d->storage = saved ? DESK_SAVED : DESK_UNSAVED;
    d->redraw = 1;
}

/* ---- drawing ------------------------------------------------------------- */

static void desk_fill(u32 x, u32 y, u32 width, u32 height, u32 color) {
    if (x >= DESK_WIDTH || y >= DESK_HEIGHT) return;
    if (width > DESK_WIDTH - x) width = DESK_WIDTH - x;
    if (height > DESK_HEIGHT - y) height = DESK_HEIGHT - y;
    u32 *row = (u32 *)WINDOW_DATA + y * DESK_WIDTH + x;
    for (; height != 0; height--, row += DESK_WIDTH)
        for (u32 i = 0; i < width; i++) row[i] = color;
}

static void desk_glyph(u32 x, u32 y, u32 scale, u8 c, u32 color) {
    if (c < 32 || c > 126) c = '?';
    for (u32 row = 0; row < 7; row++)
        for (u32 column = 0; column < 5; column++)
            if (desk_font[c - 32][row] >> (4 - column) & 1)
                desk_fill(x + column * scale, y + row * scale, scale, scale, color);
}

static void desk_text(u32 x, u32 y, u32 scale, const u8 *text, u32 length, u32 color) {
    for (u32 i = 0; i < length; i++) desk_glyph(x + i * 6 * scale, y, scale, text[i], color);
}

#define DESK_LABEL(x, y, scale, literal, color) \
    desk_text(x, y, scale, (const u8 *)(literal), sizeof(literal) - 1, color)

static u32 desk_number(u8 *text, u32 value) {
    u32 digits = 1;
    for (u32 rest = value; rest >= 10; rest /= 10) digits++;
    for (u32 i = digits; i != 0; i--, value /= 10) text[i - 1] = (u8)('0' + value % 10);
    return digits;
}

static void desk_draw_header(const struct desk *d, const u8 *version, u32 version_length) {
    desk_fill(0, 0, DESK_WIDTH, 68, DESK_HEADER);
    desk_fill(0, 68, DESK_WIDTH, 4, DESK_ACCENT);
    DESK_LABEL(32, 20, 4, "Notes", 0xFFFFFFFF);
    if (version_length != 0) {
        DESK_LABEL(164, 34, 2, "v", 0xFF9FD6D1);
        /* 30 characters end before the longest status begins. */
        desk_text(176, 34, 2, version, version_length < 30 ? version_length : 30, 0xFF9FD6D1);
    } else DESK_LABEL(164, 34, 2, "no package", 0xFF9AA9B8);

    const u8 *status = desk_status[d->storage];
    u32 length = 0;
    while (status[length] != 0) length++;
    u32 x = DESK_WIDTH - 32 - length * DESK_ADVANCE;
    desk_fill(x - 18, 37, 8, 8, desk_status_color[d->storage]);
    desk_text(x, 34, 2, status, length, desk_status_color[d->storage]);
}

static void desk_draw_page(const struct desk *d) {
    desk_fill(0, 72, DESK_WIDTH, DESK_HEIGHT - 72, DESK_BACK);
    desk_fill(31, 87, 898, 450, DESK_EDGE);
    desk_fill(32, 88, 896, 448, DESK_PAPER);
    for (u32 row = 0; row < DESK_ROWS; row++)
        desk_fill(32, DESK_TEXT_Y + row * DESK_LINE + 19, 896, 1, DESK_RULE);
    desk_fill(80, 88, 2, 448, DESK_MARGIN);

    /* Scroll just far enough to show the caret. */
    struct desk_spot caret = desk_locate(d, d->caret);
    u32 top = caret.row < DESK_ROWS ? 0 : caret.row - DESK_ROWS + 1;
    struct desk_spot spot = { 0, 0 };
    for (u32 i = 0; i < d->length; i++) {
        desk_wrap(d, i, &spot);
        if (spot.row >= top + DESK_ROWS) break;
        if (spot.row >= top && d->text[i] != '\n')
            desk_glyph(DESK_TEXT_X + spot.column * DESK_ADVANCE, DESK_TEXT_Y + (spot.row - top) * DESK_LINE + 2,
                       2, d->text[i], DESK_INK);
        desk_step(d, i, &spot);
    }
    if (d->length == 0) DESK_LABEL(DESK_TEXT_X + 6, DESK_TEXT_Y + 2, 2, "Start typing", 0xFF9AA9B8);
    desk_fill(DESK_TEXT_X + caret.column * DESK_ADVANCE - 2, DESK_TEXT_Y + (caret.row - top) * DESK_LINE,
              2, 18, d->focused ? DESK_ACCENT : DESK_EDGE);
}

static void desk_draw_footer(const struct desk *d) {
    if (d->confirm) DESK_LABEL(32, 560, 2, "Clear the whole note?  Enter: clear   Any other key: keep", DESK_WARNING);
    else if (d->full) DESK_LABEL(32, 560, 2, "This note is full. Delete some text to add more.", DESK_WARNING);
    else DESK_LABEL(32, 560, 2, "Type to write   Arrows: move   Ctrl+L: clear note", DESK_MUTED);
    u8 count[24];
    u32 length = desk_number(count, d->length);
    count[length++] = '/';
    length += desk_number(count + length, DESK_TEXT_MAX);
    desk_text(DESK_WIDTH - 32 - length * DESK_ADVANCE, 560, 2, count, length, DESK_MUTED);
}

/* Draw and present one frame, then wait for its reply: 1 is shown, 2 is
 * superseded by a configure that is on its way. False if it was refused. */
static int desk_present(struct desk *d, const u8 *version, u32 version_length) {
    int serial = d->serial;
    d->redraw = 0;
    desk_drain(&d->window);
    desk_draw_header(d, version, version_length);
    desk_draw_page(d);
    desk_draw_footer(d);
    /* An empty damage box is the whole frame. */
    const u32 frame[] = { (u32)d->sid, (u32)serial, DESK_WIDTH * 4, 0, 0, 0, 0 };
    send_shared(&d->window, DESK_PRESENT, frame, sizeof frame / sizeof *frame, (const u8 *)WINDOW_DATA,
                DESK_WIDTH * DESK_HEIGHT * 4);
    int reply = desk_answer(d);
    /* A refusal does not matter if the window was configured again meanwhile. */
    return reply == 1 || reply == 2 || d->serial != serial || d->closing;
}

/* ---- program ------------------------------------------------------------- */

/* Runs until the window is closed. noinline keeps the text off init's frame. */
static __attribute__((noinline)) int desktop(unsigned window_slot, unsigned block_slot,
                                             const unsigned char *version, unsigned version_length) {
    /* Set field by field: an initializer for all of it could call memset. */
    struct desk d;
    d.window = client(WINDOW, window_slot);
    d.storage = DESK_DETACHED;
    d.sid = -1;
    d.early = -1;
    d.serial = -1;
    d.waiting = 0;
    d.reply = 0;
    d.focused = 0;
    d.closing = 0;
    d.caps = 0;
    d.confirm = 0;
    d.full = 0;
    d.changed = 0;
    d.redraw = 0;
    d.length = 0;
    d.caret = 0;
    if (block_slot != 0) {
        d.block = client(BLOCK, block_slot);
        desk_load(&d);
    }

    /* W, H, Flags, X, Y, Placement */
    static const u32 open[] = { DESK_WIDTH, DESK_HEIGHT, DESK_FLAGS, 0, 0, 0 };
    send_shared(&d.window, DESK_OPEN, open, sizeof open / sizeof *open, 0, 0);
    int sid = desk_answer(&d);
    if (sid < 0) return EXIT_WINDOW;
    require(d.early < 0 || d.early == sid, EXIT_WINDOW);
    d.sid = sid;

    int status = EXIT_OK;
    while (!d.closing) {
        /* Handle what has arrived, then store it, then show it: the status in
         * the header is always about the text below it. */
        if (desk_pending(&d)) desk_take(&d);
        else if (d.changed) desk_save(&d);
        else if (d.redraw && d.serial >= 0) {
            if (!desk_present(&d, version, version_length)) {
                status = EXIT_WINDOW;
                break;
            }
        } else desk_take(&d);
    }
    if (d.changed) desk_save(&d);
    send_word(&d.window, DESK_DESTROY, (u32)d.sid);
    desk_answer(&d);
    return status;
}
