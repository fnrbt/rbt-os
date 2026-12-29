/* The page budgets that the host enforces for one engine instance, counted here as
 * it counts them. The host states both limits when it launches the instance: they
 * have no default here. Not included, because no request can spend it: memory for
 * image frames, page tables and shared control pages. */
#pragma once

/* The host's launch record (writeEngineBudget in os/usermode.fs), at the start of
 * the last exchange page. Any change to it needs a new version, in both places. */
#define BUDGET_MAGIC   0x3147445542544252ULL /* "RBTBUDG1" */
#define BUDGET_VERSION 1u
typedef struct {
    ULONG64 Magic;
    ULONG Version, Size;
    ULONG SectionPages; /* Section backings, and private pages of copy-on-write views. */
    ULONG SparsePages;  /* Committed sparse pages of all processes together. Zero if
                         * this boot has no sparse range. */
} BUDGET_GRANT;

/* NT counts committed pages in signed 32-bit steps. */
#define BUDGET_MAX_PAGES 0x7fffffffu

typedef struct {
    SIZE_T Limit, Used;
} MEMORY_BUDGET;

/* FALSE if the pages of the instance do not add up to a total that NT can count. */
static BOOLEAN budget_total(SIZE_T resident, SIZE_T section, SIZE_T sparse, SIZE_T *total)
{
    if (resident > BUDGET_MAX_PAGES || section > BUDGET_MAX_PAGES - resident ||
        sparse > BUDGET_MAX_PAGES - resident - section) return FALSE;
    *total = resident + section + sparse;
    return TRUE;
}

/* Consume the launch record: its bytes are zero afterwards, valid or not. FALSE,
 * and no change to the budgets, unless it is exactly what this version expects. */
static BOOLEAN budget_take(BUDGET_GRANT *launch, MEMORY_BUDGET *section, MEMORY_BUDGET *sparse)
{
    const BUDGET_GRANT grant = *launch;
    SIZE_T total;
    *launch = (BUDGET_GRANT){0};
    if (grant.Magic != BUDGET_MAGIC || grant.Version != BUDGET_VERSION || grant.Size != sizeof(grant) ||
        !grant.SectionPages || !budget_total(0, grant.SectionPages, grant.SparsePages, &total)) return FALSE;
    *section = (MEMORY_BUDGET){grant.SectionPages, 0};
    *sparse = (MEMORY_BUDGET){grant.SparsePages, 0};
    return TRUE;
}

/* FALSE, and no change, if the host could not have granted this. */
static BOOLEAN budget_charge(MEMORY_BUDGET *budget, SIZE_T pages)
{
    if (pages > budget->Limit - budget->Used) return FALSE;
    budget->Used += pages;
    return TRUE;
}

static BOOLEAN budget_refund(MEMORY_BUDGET *budget, SIZE_T pages)
{
    if (pages > budget->Used) return FALSE;
    budget->Used -= pages;
    return TRUE;
}

#define COPY_WORDS(pages) (((pages) + 31) / 32)

/* TRUE the first time that a page of a view is marked. */
static BOOLEAN copy_mark(ULONG *bits, SIZE_T page)
{
    const ULONG bit = 1u << (page % 32);
    if (bits[page / 32] & bit) return FALSE;
    bits[page / 32] |= bit;
    return TRUE;
}
