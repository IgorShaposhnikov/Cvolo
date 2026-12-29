#include <stdio.h>

static void set_both(int * restrict first, int * restrict second)
{
    *first = 20;
    *second = 22;
}

int main(void)
{
    int left = 0;
    int right = 0;
    set_both(&left, &right);
    printf("%d\n", left + right);
    return 0;
}
