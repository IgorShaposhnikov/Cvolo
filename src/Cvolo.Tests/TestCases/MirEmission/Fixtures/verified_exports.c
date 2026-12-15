#include <stdint.h>
#include <stdbool.h>

extern int32_t verified_add(int32_t left, int32_t right);
extern bool verified_check(bool flag, int32_t value);

int main(void)
{
	if (verified_add(19, 23) != 42)
		return 1;

	if (!verified_check(true, 7) || verified_check(false, 7) || verified_check(true, -1))
		return 2;

	return 0;
}
