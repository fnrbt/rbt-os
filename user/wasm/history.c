// The Lights instance owns a page. One ring slot holds the current board;
// the rest hold the most recent moves, even after the move count wraps it.
typedef unsigned long long word;
enum { slots = 8192 };
struct game {
    unsigned moves, available;
    unsigned boards[slots];
};

// The only import is the pure Lights transition, not a history service.
__attribute__((import_module("rbt"), import_name("call")))
extern word lights(word input);

// Actions 0..24 press, 25..27 start, 28 undo. Return moves:board.
word history(word action) {
    volatile struct game *game = (volatile struct game *)0;
    unsigned moves = game->moves, available = game->available;
    unsigned board = game->boards[moves % slots];
    unsigned previous = game->boards[(moves - 1) % slots];
    unsigned candidate = lights((action << 32) | board);

    // Both reads and the pure import are unconditional: the linear profile
    // uses selects, not branches. A refused action rewrites the same state.
    unsigned start = action - 25 < 3;
    unsigned press = (action < 25) & (board != 0);
    unsigned undo = (action == 28) & (available != 0);
    unsigned next = (start | press) ? candidate : (undo ? previous : board);
    unsigned count = start ? 0 : moves + press - undo;
    unsigned depth = available + press - undo;
    game->available = start ? 0 : (depth < slots ? depth : slots - 1);
    game->moves = count;
    game->boards[count % slots] = next;
    return ((word)count << 32) | next;
}
