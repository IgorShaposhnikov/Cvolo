#include <stdint.h>
#include <stdbool.h>

int32_t native_version = 7;
int32_t native_counter = 10;
int32_t* native_pointer = &native_counter;
_Bool native_flag = true;

void native_bump_version(void)
{
	native_version += 1;
}

_Bool native_read_flag(void)
{
	return native_flag;
}
