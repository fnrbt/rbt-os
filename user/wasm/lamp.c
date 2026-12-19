// Low word: board. High bytes, low to high: lamp index, cursor, x, y.
// Shade a 10x10 sprite around a half-pixel center using doubled coordinates.
typedef unsigned long long word;

word lamp(word input) {
    unsigned board = input, sprite = input >> 32;
    unsigned tile = sprite & 31, cursor = (sprite >> 8) & 31;
    unsigned x = (sprite >> 16) & 255, y = sprite >> 24;
    unsigned dx = x * 2 - 9, dy = y * 2 - 9;
    unsigned radius2 = dx * dx + dy * dy;
    unsigned lit = (board >> tile) & 1;
    unsigned face = lit ? 0xffd166u : 0x25344au;
    unsigned bevel = lit ? 0xe89439u : 0x192539u;
    unsigned shine = lit ? 0xfff1b5u : 0x40536au;
    unsigned rim = y < 5 ? shine : bevel;
    unsigned ring = (tile == cursor || !board) ? 0x63ead0u : rim;
    unsigned glass = radius2 < 40 ? face : rim;
    unsigned socket = radius2 < 90 ? ring : 0x101927u;
    return radius2 < 64 ? glass : socket;
}
