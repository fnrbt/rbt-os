#pragma once
/* Which slots and bulk pages of the window in cow_volume.h are leased: one bit each,
 * set while leased. The caller owns the words, starts them at zero and serializes
 * every call. Needs no other header, so that cow_lease_test.c can test it on a host.
 *
 * ReactOS's RtlFindClearBits is no substitute: it can miss a run that only fits at
 * the very end, such as the whole bitmap. */

typedef unsigned int COW_LEASE_WORD;
_Static_assert((COW_LEASE_WORD)-1 == 0xffffffffu, "a lease word has 32 bits");

#define COW_LEASE_WORDS(capacity) (((capacity) + 31) / 32)
#define COW_LEASE_NONE 0xffffffffu

/* The range must be inside the capacity. */
static void cow_lease_mark(COW_LEASE_WORD *words, unsigned int first, unsigned int count, int leased)
{
    for (unsigned int bit = first; count; bit++, count--) {
        const COW_LEASE_WORD mask = 1u << (bit % 32);
        if (leased) words[bit / 32] |= mask;
        else words[bit / 32] &= ~mask;
    }
}

/* Lease the first free range of this length, and return where it starts.
 * COW_LEASE_NONE, and no change, if there is none or the length is zero. */
static unsigned int cow_lease_take(COW_LEASE_WORD *words, unsigned int capacity, unsigned int count)
{
    unsigned int run = 0;
    for (unsigned int bit = 0; bit < capacity; bit++) {
        if (words[bit / 32] & 1u << (bit % 32)) {
            run = 0;
        } else if (++run == count) {
            const unsigned int first = bit + 1 - count;
            cow_lease_mark(words, first, count, 1);
            return first;
        }
    }
    return COW_LEASE_NONE;
}

/* End the lease of a range that cow_lease_take returned. */
static void cow_lease_release(COW_LEASE_WORD *words, unsigned int first, unsigned int count)
{
    cow_lease_mark(words, first, count, 0);
}
