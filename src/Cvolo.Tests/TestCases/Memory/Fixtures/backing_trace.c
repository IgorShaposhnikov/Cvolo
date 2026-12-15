/*
 * Test-only allocator probe. The generated Cvolo module calls these
 * symbols instead of malloc/free. All allocations and releases still
 * execute against the host CRT, with a distinct identity for each
 * acquisition (including reuse of a previous address).
 */
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>

#define MAX_ALLOCATIONS 64

static void *live[MAX_ALLOCATIONS];
static int acquisitions;

/* Cvolo's registered native malloc contract accepts a 64-bit size. */
void *CvoloTestAlloc(uint64_t size)
{
    if (acquisitions == MAX_ALLOCATIONS || size > SIZE_MAX)
        abort();

    void *value = malloc((size_t)size);
    if (value == NULL)
        abort();

    live[acquisitions] = value;
    ++acquisitions;
    printf("alloc %d\n", acquisitions);
    return value;
}

void CvoloTestFree(void *value)
{
    if (value == NULL)
        abort();

    for (int index = 0; index < acquisitions; ++index)
    {
        if (live[index] != value)
            continue;

        live[index] = NULL;
        free(value);
        printf("free %d\n", index + 1);
        return;
    }

    /* A duplicate release or a non-allocated address is a test failure. */
    abort();
}
