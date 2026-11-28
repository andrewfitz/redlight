#define _WIN32_WINNT 0x0A00
#include <stdint.h>
#include <windows.h>

enum {
    PROBE_OK = 0,
    PROBE_INVALID_ARGUMENT = 1,
    PROBE_UNSUPPORTED_ABI = 2,
    PROBE_WIN32_ERROR = 3
};

// ABI v1. After successful pointer validation, all outputs are initialized
// even when the request fails. The Win32 code is separate from the ABI status.
__declspec(dllexport) uint32_t __cdecl redlight_probe_query_v1(
    uint32_t abi_version,
    uint16_t *process_machine,
    uint16_t *native_machine,
    uint32_t *win32_error
) {
    USHORT process = IMAGE_FILE_MACHINE_UNKNOWN;
    USHORT native = IMAGE_FILE_MACHINE_UNKNOWN;

    if (!process_machine || !native_machine || !win32_error) {
        return PROBE_INVALID_ARGUMENT;
    }
    *process_machine = IMAGE_FILE_MACHINE_UNKNOWN;
    *native_machine = IMAGE_FILE_MACHINE_UNKNOWN;
    *win32_error = ERROR_SUCCESS;

    if (abi_version != 1) {
        return PROBE_UNSUPPORTED_ABI;
    }
    if (!IsWow64Process2(GetCurrentProcess(), &process, &native)) {
        *win32_error = GetLastError();
        return PROBE_WIN32_ERROR;
    }

    *process_machine = process;
    *native_machine = native;
    return PROBE_OK;
}
