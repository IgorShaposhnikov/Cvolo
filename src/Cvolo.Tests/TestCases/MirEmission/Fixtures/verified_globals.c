#include <stdint.h>

int32_t native_version = 7;
int32_t native_counter = 10;
int32_t* native_pointer = &native_counter;

void native_bump_version(void)
{
	native_version += 1;
}
