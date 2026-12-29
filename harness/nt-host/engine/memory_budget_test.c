/* Host regression test of memory_budget.h: how the launch record is taken, and how
 * pages are charged, refunded and marked. */
#include <stddef.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>

typedef uint32_t ULONG;
typedef uint64_t ULONG64;
typedef uint8_t BOOLEAN;
typedef size_t SIZE_T;
#define TRUE 1
#define FALSE 0
#include "memory_budget.h"

#define CHECK(test) do { \
    if (!(test)) { \
        fprintf(stderr, "memory_budget_test.c:%d: %s\n", __LINE__, #test); \
        exit(1); \
    } \
} while (0)

/* The record as the host writes it: little-endian words at fixed offsets. */
typedef union {
    BUDGET_GRANT Grant;
    ULONG Words[1024];
    uint8_t Bytes[4096];
} LAUNCH_PAGE;

enum { MAGIC_LOW, MAGIC_HIGH, VERSION, SIZE, SECTION, SPARSE, RECORD_WORDS };

static void launch(LAUNCH_PAGE *page, ULONG section, ULONG sparse)
{
    memset(page, 0, sizeof(*page));
    memcpy(page->Bytes, "RBTBUDG1", 8);
    page->Words[VERSION] = 1;
    page->Words[SIZE] = 24;
    page->Words[SECTION] = section;
    page->Words[SPARSE] = sparse;
}

static BOOLEAN blank(const LAUNCH_PAGE *page)
{
    for (size_t i = 0; i < sizeof(page->Bytes); ++i) if (page->Bytes[i]) return FALSE;
    return TRUE;
}

/* A refused record is consumed as well, and leaves both budgets alone. */
static void refuse(LAUNCH_PAGE *page)
{
    MEMORY_BUDGET section = {7, 3}, sparse = {9, 4};
    CHECK(!budget_take(&page->Grant, &section, &sparse));
    CHECK(section.Limit == 7 && section.Used == 3 && sparse.Limit == 9 && sparse.Used == 4);
    CHECK(blank(page));
}

static void test_launch(void)
{
    static LAUNCH_PAGE page;
    MEMORY_BUDGET section = {1, 1}, sparse = {1, 1};
    CHECK(sizeof(BUDGET_GRANT) == RECORD_WORDS * sizeof(ULONG));

    /* The limits are the host's, whatever they are, and nothing is used yet. */
    launch(&page, 1234, 56789);
    CHECK(budget_take(&page.Grant, &section, &sparse));
    CHECK(section.Limit == 1234 && !section.Used && sparse.Limit == 56789 && !sparse.Used);
    CHECK(blank(&page));
    refuse(&page); /* Only once. A host that writes no record looks the same. */

    /* Only the record is cleared: the rest of the page is not ours. */
    launch(&page, 1, 1);
    page.Words[RECORD_WORDS] = 0xa5a5a5a5;
    CHECK(budget_take(&page.Grant, &section, &sparse) && page.Words[RECORD_WORDS] == 0xa5a5a5a5);

    /* Without the sparse range, nothing can be committed there. */
    launch(&page, 10, 0);
    CHECK(budget_take(&page.Grant, &section, &sparse));
    CHECK(section.Limit == 10 && !sparse.Limit && budget_charge(&sparse, 0) && !budget_charge(&sparse, 1));

    /* Any wrong bit of the magic, version or size. */
    for (ULONG bit = 0; bit < SECTION * 32; ++bit) {
        launch(&page, 1234, 56789);
        page.Words[bit / 32] ^= 1u << (bit % 32);
        refuse(&page);
    }

    launch(&page, 0, 56789);
    refuse(&page);
    launch(&page, BUDGET_MAX_PAGES, 1);
    refuse(&page);
    launch(&page, 1, UINT32_MAX);
    refuse(&page);
    launch(&page, UINT32_MAX, UINT32_MAX);
    refuse(&page);
    launch(&page, BUDGET_MAX_PAGES - 1, 1);
    CHECK(budget_take(&page.Grant, &section, &sparse));
}

static void test_total(void)
{
    SIZE_T total = 5;
    CHECK(budget_total(2048, 1234, 56789, &total) && total == 2048 + 1234 + 56789);
    CHECK(budget_total(1, BUDGET_MAX_PAGES - 2, 1, &total) && total == BUDGET_MAX_PAGES);
    /* Each part fits, but not the sum. */
    CHECK(!budget_total(2, BUDGET_MAX_PAGES - 2, 1, &total));
    CHECK(!budget_total(SIZE_MAX, 1, 1, &total) && !budget_total(1, SIZE_MAX, 1, &total));
    CHECK(!budget_total(1, 1, SIZE_MAX, &total) && total == BUDGET_MAX_PAGES);
}

/* Both budgets of one launch, spent to the last page and given back. */
static void test_accounts(void)
{
    static LAUNCH_PAGE page;
    MEMORY_BUDGET section, sparse;
    launch(&page, 100, 300);
    CHECK(budget_take(&page.Grant, &section, &sparse));

    CHECK(!budget_refund(&section, 1) && section.Used == 0);
    CHECK(!budget_charge(&section, 101) && !budget_charge(&section, SIZE_MAX) && section.Used == 0);
    CHECK(budget_charge(&section, 99) && budget_charge(&section, 1));
    CHECK(section.Used == 100 && budget_charge(&section, 0) && !budget_charge(&section, 1));

    /* A full budget does not limit the other one. */
    CHECK(budget_charge(&sparse, 300) && !budget_charge(&sparse, 1));
    CHECK(!budget_refund(&section, 101) && section.Used == 100);
    CHECK(budget_refund(&section, 40) && !budget_charge(&section, 41) && budget_charge(&section, 40));
    CHECK(budget_refund(&section, 100) && section.Used == 0 && sparse.Used == 300);
    CHECK(budget_refund(&sparse, 300) && !budget_refund(&sparse, 1) && sparse.Used == 0);
}

static void test_copies(void)
{
    /* Exactly the words that the pages need: the sanitizer checks the bounds. */
    static const SIZE_T sizes[] = {1, 31, 32, 33, 4096};
    for (size_t i = 0; i < sizeof(sizes) / sizeof(sizes[0]); ++i) {
        ULONG *bits = calloc(COPY_WORDS(sizes[i]), sizeof(*bits));
        CHECK(bits);
        for (SIZE_T page = 0; page < sizes[i]; ++page) CHECK(copy_mark(bits, page) && !copy_mark(bits, page));
        for (SIZE_T page = 0; page < sizes[i]; ++page) CHECK(!copy_mark(bits, page));
        free(bits);
    }
}

int main(void)
{
    test_launch();
    test_total();
    test_accounts();
    test_copies();
    puts("PASS: memory_budget_test");
    return 0;
}
