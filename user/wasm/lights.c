// 5x5 row-major bitboard. Simultaneous presses cancel at intersections.
typedef unsigned long long word;

static inline unsigned toggle(unsigned presses) {
    const unsigned left = 0x0108421u, right = left << 4;
    return (presses ^ (presses << 5) ^ (presses >> 5) ^
            ((presses & ~left) >> 1) ^ ((presses & ~right) << 1)) & 0x1ffffffu;
}

// Low word: board. High word: press 0..24 or start puzzle 25..27.
// Build the puzzles from sets of presses so each is solvable by construction.
word lights(word input) {
    unsigned board = input, action = input >> 32;
    unsigned puzzle = action == 25 ? toggle(0x0050140u) :
                      action == 26 ? toggle(0x1121091u) : toggle(0x1262ec1u);
    unsigned next = board ^ toggle(1u << (action & 31));
    return action >= 25 ? puzzle : (board ? next : 0u);
}
