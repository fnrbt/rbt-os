/*
 * QEMU BIOS e820 routines
 *
 * Copyright (c) 2003-2004 Fabrice Bellard
 *
 * SPDX-License-Identifier: MIT
 */

#include "qemu/osdep.h"
#include "qemu/bswap.h"
#include "e820_memory_layout.h"

static size_t e820_entries;
static struct e820_entry *e820_table;
static gboolean e820_done;

void e820_add_entry(uint64_t address, uint64_t length, uint32_t type)
{
    assert(!e820_done);

    /* new "etc/e820" file -- include ram and reserved entries */
    e820_table = g_renew(struct e820_entry, e820_table, e820_entries + 1);
    e820_table[e820_entries].address = cpu_to_le64(address);
    e820_table[e820_entries].length = cpu_to_le64(length);
    e820_table[e820_entries].type = cpu_to_le32(type);
    e820_entries++;
}

bool e820_is_done(void)
{
    return e820_done;
}

/*
 * Mark [address, address + length) as @type (e.g. E820_RESERVED): RAM entries
 * overlapping it are trimmed or split so the table stays non-overlapping, as
 * real firmware reports it, then the new entry is appended.
 */
void e820_reserve_ram_range(uint64_t address, uint64_t length, uint32_t type)
{
    uint64_t end = address + length;
    size_t n = e820_entries;
    struct e820_entry *old = e820_table;

    assert(!e820_done);
    e820_table = NULL;
    e820_entries = 0;
    for (size_t i = 0; i < n; i++) {
        uint64_t a = le64_to_cpu(old[i].address);
        uint64_t e = a + le64_to_cpu(old[i].length);
        uint32_t t = le32_to_cpu(old[i].type);

        if (t != E820_RAM || e <= address || a >= end) {
            e820_add_entry(a, e - a, t);
            continue;
        }
        if (a < address) {
            e820_add_entry(a, address - a, t);
        }
        if (e > end) {
            e820_add_entry(end, e - end, t);
        }
    }
    g_free(old);
    e820_add_entry(address, length, type);
}

int e820_get_table(struct e820_entry **table)
{
    e820_done = true;

    if (table) {
        *table = e820_table;
    }

    return e820_entries;
}

bool e820_get_entry(int idx, uint32_t type, uint64_t *address, uint64_t *length)
{
    if (idx < e820_entries && e820_table[idx].type == cpu_to_le32(type)) {
        *address = le64_to_cpu(e820_table[idx].address);
        *length = le64_to_cpu(e820_table[idx].length);
        return true;
    }
    return false;
}
