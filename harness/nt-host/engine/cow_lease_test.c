/* Host regression test of cow_lease.h, the same code that the driver uses. Needs only
 * a C compiler. From this directory:
 *
 *   cc -std=c11 -Wall -Wextra -Werror -o /tmp/cow_lease_test cow_lease_test.c && /tmp/cow_lease_test
 */
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

#include "cow_lease.h"

#define CHECK(test) do { \
    if (!(test)) { \
        fprintf(stderr, "cow_lease_test.c:%d: %s\n", __LINE__, #test); \
        exit(1); \
    } \
} while (0)

enum { PAGES = 512, SLOTS = 32, WORDS = COW_LEASE_WORDS(PAGES) };
#define GUARD 0xa5c3965au

/* The words that a test leases from, with a guard on each side. */
static COW_LEASE_WORD memory[WORDS + 2];
static COW_LEASE_WORD *const words = memory + 1;

/* Clear the words for this capacity. All others become guards. */
static void reset(unsigned int capacity)
{
    for (unsigned int i = 0; i < WORDS + 2; i++) memory[i] = GUARD;
    memset(words, 0, COW_LEASE_WORDS(capacity) * sizeof(*words));
}

/* Exactly the bits in [first, first + count) are set, and no guard has changed. */
static void check_only(unsigned int capacity, unsigned int first, unsigned int count)
{
    const unsigned int used = COW_LEASE_WORDS(capacity);
    CHECK(memory[0] == GUARD);
    for (unsigned int i = used; i <= WORDS; i++) CHECK(words[i] == GUARD);
    for (unsigned int bit = 0; bit < used * 32; bit++)
        CHECK((words[bit / 32] >> (bit % 32) & 1u) == (bit >= first && bit - first < count));
}

/* The whole capacity in one lease, whether or not it ends on a word. */
static void test_full(unsigned int capacity)
{
    reset(capacity);
    for (int round = 0; round < 2; round++) {
        CHECK(cow_lease_take(words, capacity, capacity) == 0);
        check_only(capacity, 0, capacity);
        CHECK(cow_lease_take(words, capacity, 1) == COW_LEASE_NONE);
        CHECK(cow_lease_take(words, capacity, capacity) == COW_LEASE_NONE);
        check_only(capacity, 0, capacity);
        cow_lease_release(words, 0, capacity);
        check_only(capacity, 0, 0);
    }
}

/* One more than the capacity, or than what is left of it, is refused without change. */
static void test_one_short(void)
{
    reset(PAGES - 1);
    CHECK(cow_lease_take(words, PAGES - 1, PAGES) == COW_LEASE_NONE);
    check_only(PAGES - 1, 0, 0);

    reset(PAGES);
    CHECK(cow_lease_take(words, PAGES, PAGES + 1) == COW_LEASE_NONE);
    CHECK(cow_lease_take(words, PAGES, COW_LEASE_NONE) == COW_LEASE_NONE);
    CHECK(cow_lease_take(words, PAGES, 0) == COW_LEASE_NONE);
    check_only(PAGES, 0, 0);
    CHECK(cow_lease_take(words, PAGES, 1) == 0);
    CHECK(cow_lease_take(words, PAGES, PAGES) == COW_LEASE_NONE);
    check_only(PAGES, 0, 1);
}

/* A range of every length that only fits at the last possible start. */
static void test_final_start(void)
{
    for (unsigned int count = 1; count < PAGES; count++) {
        const unsigned int start = PAGES - count;
        reset(PAGES);
        CHECK(cow_lease_take(words, PAGES, start) == 0);
        CHECK(cow_lease_take(words, PAGES, count + 1) == COW_LEASE_NONE);
        check_only(PAGES, 0, start);
        CHECK(cow_lease_take(words, PAGES, count) == start);
        check_only(PAGES, 0, PAGES);
        cow_lease_release(words, 0, start);
        check_only(PAGES, start, count);
    }
}

/* Free ranges that cross words, between leases that must not change. */
static void test_fragments(void)
{
    reset(PAGES);
    CHECK(cow_lease_take(words, PAGES, PAGES) == 0);
    cow_lease_release(words, 30, 4);   /* 30 to 33 */
    cow_lease_release(words, 60, 40);  /* 60 to 99, with all of one word */
    cow_lease_release(words, 200, 10); /* 200 to 209 */

    CHECK(cow_lease_take(words, PAGES, 41) == COW_LEASE_NONE); /* 54 are free, but apart. */
    CHECK(cow_lease_take(words, PAGES, 5) == 60);
    CHECK(cow_lease_take(words, PAGES, 4) == 30);
    CHECK(cow_lease_take(words, PAGES, 35) == 65);
    CHECK(cow_lease_take(words, PAGES, 11) == COW_LEASE_NONE);
    CHECK(cow_lease_take(words, PAGES, 10) == 200);
    check_only(PAGES, 0, PAGES);

    /* Two neighbours, released apart, are one range again. */
    cow_lease_release(words, 65, 35);
    CHECK(cow_lease_take(words, PAGES, 40) == COW_LEASE_NONE);
    cow_lease_release(words, 60, 5);
    CHECK(cow_lease_take(words, PAGES, 40) == 60);
    check_only(PAGES, 0, PAGES);
}

/* Every slot in order, then none, then whichever is released. */
static void test_slots(void)
{
    reset(SLOTS);
    for (unsigned int slot = 0; slot < SLOTS; slot++) {
        CHECK(cow_lease_take(words, SLOTS, 1) == slot);
        check_only(SLOTS, 0, slot + 1);
    }
    CHECK(cow_lease_take(words, SLOTS, 1) == COW_LEASE_NONE);
    for (unsigned int slot = 0; slot < SLOTS; slot++) {
        cow_lease_release(words, slot, 1);
        CHECK(cow_lease_take(words, SLOTS, 1) == slot);
        CHECK(cow_lease_take(words, SLOTS, 1) == COW_LEASE_NONE);
    }
    check_only(SLOTS, 0, SLOTS);
}

int main(void)
{
    test_full(PAGES);
    test_full(PAGES - 3); /* A window of 2 MiB: its first three pages are not bulk. */
    test_full(29);        /* The smallest window. */
    test_full(1);
    test_one_short();
    test_final_start();
    test_fragments();
    test_slots();
    puts("cow_lease_test: ok");
    return 0;
}
