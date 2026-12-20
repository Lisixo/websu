#include <stdint.h>

/*
 * See issue dotnet/runtime#129900
 */
uint32_t __wrap_SystemNative_TryGetUInt32OSThreadId(void)
{
    return UINT32_MAX;
}
