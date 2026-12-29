#include <stddef.h>
#include <stdint.h>

int unicode_string_probe(const char *bytes, size_t length, unsigned int scalar)
{
    static const unsigned char expected[] = { 0x41, 0xD0, 0xAF, 0xF0, 0x9F, 0x98, 0x80 };
    if (bytes == NULL)
        return 1;

    if (length != sizeof(expected))
        return 2;

    for (size_t index = 0; index < sizeof(expected); index++)
    {
        if ((unsigned char)bytes[index] != expected[index])
            return 10 + (int)index;
    }

    if (bytes[length] != '\0')
        return 20;

    if (scalar != 0x1F600u)
        return 21;

    return 0;
}
