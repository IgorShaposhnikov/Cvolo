#include <stdint.h>
#include <stdbool.h>

int32_t native_version = 7;
int32_t native_counter = 10;
int32_t* native_pointer = &native_counter;
_Bool native_flag = true;

struct native_pair { int32_t x; int32_t y; };
struct native_pair native_pair = { 30, 12 };
int32_t native_values[2] = { 0, 12 };
struct native_unused { struct native_pair pair; int64_t stamp; };
struct native_unused native_unused = { { 1, 2 }, 3 };
union native_number { int64_t integer; double real; };
union native_number native_number = { .integer = 37 };

void native_bump_version(void)
{
	native_version += 1;
}

_Bool native_read_flag(void)
{
	return native_flag;
}

int32_t native_read_pair_x(void)
{
	return native_pair.x;
}
