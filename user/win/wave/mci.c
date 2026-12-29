// winmm.dll: MCI commands, on a system without MCI drivers.
//
// None is installed, so none can be opened and no device ID is valid. What remains is what MCI itself
// answers: the inventory, which is empty, closing all devices, and why a device cannot be opened.
// Names are never looked up, neither as files nor as host devices. This needs no grant.
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <mmsystem.h>

enum { CommonFlags = MCI_NOTIFY | MCI_WAIT };

// The result of a command that has nothing left to do but notify. MM_MCINOTIFY is a window message,
// which this DLL cannot post, so refuse rather than leave the application waiting for it. A command
// that fails never notifies.
static MCIERROR finish(DWORD flags, const void *parameters)
{
    if (!(flags & MCI_NOTIFY)) return 0;
    return parameters ? MCIERR_UNSUPPORTED_FUNCTION : MCIERR_NULL_PARAMETER_BLOCK;
}

static MCIERROR system_info(MCIDEVICEID device, DWORD flags, const MCI_SYSINFO_PARMSA *parameters)
{
    const DWORD queries = MCI_SYSINFO_QUANTITY | MCI_SYSINFO_NAME | MCI_SYSINFO_INSTALLNAME;
    if (!parameters) return MCIERR_NULL_PARAMETER_BLOCK;
    if (flags & ~(queries | MCI_SYSINFO_OPEN | CommonFlags)) return MCIERR_UNRECOGNIZED_KEYWORD;
    if (!parameters->lpstrReturn) return MCIERR_PARAM_OVERFLOW; // Whatever the query.

    switch (flags & queries) {
    case 0:
        return MCIERR_MISSING_PARAMETER;
    case MCI_SYSINFO_QUANTITY: {
        // Installed or open, of any one type or of all: the number is zero.
        const DWORD quantity = 0;
        if (parameters->dwRetSize < sizeof(quantity)) return MCIERR_PARAM_OVERFLOW;
        MCIERROR result = finish(flags, parameters);
        // As documented, a binary DWORD in spite of the member's type. It may be misaligned.
        if (!result) __builtin_memcpy(parameters->lpstrReturn, &quantity, sizeof(quantity));
        return result;
    }
    case MCI_SYSINFO_NAME:
        return MCIERR_OUTOFRANGE; // dwNumber counts from one up to the quantity.
    case MCI_SYSINFO_INSTALLNAME:
        if (flags & MCI_SYSINFO_OPEN) return MCIERR_FLAGS_NOT_COMPATIBLE;
        return device == MCI_ALL_DEVICE_ID ? MCIERR_CANNOT_USE_ALL : MCIERR_INVALID_DEVICE_NAME;
    default:
        return MCIERR_FLAGS_NOT_COMPATIBLE; // More than one query.
    }
}

static MCIERROR open_device(DWORD flags, const MCI_OPEN_PARMSA *parameters)
{
    // The high word is for flags that only the device type's driver knows.
    const DWORD known = 0xffff0000 | MCI_OPEN_SHAREABLE | MCI_OPEN_ELEMENT | MCI_OPEN_ALIAS |
                        MCI_OPEN_ELEMENT_ID | MCI_OPEN_TYPE_ID | MCI_OPEN_TYPE | CommonFlags;
    if (!parameters) return MCIERR_NULL_PARAMETER_BLOCK;
    if (flags & ~known) return MCIERR_UNRECOGNIZED_KEYWORD;

    // Each _ID flag says that the string is a number instead, so it must not be read.
    BOOL type = !!(flags & MCI_OPEN_TYPE), typeNumber = !!(flags & MCI_OPEN_TYPE_ID);
    BOOL element = !!(flags & MCI_OPEN_ELEMENT), elementNumber = !!(flags & MCI_OPEN_ELEMENT_ID);
    if ((typeNumber && !type) || (elementNumber && !element)) return MCIERR_MISSING_PARAMETER;
    if (!type && (!element || elementNumber)) return MCIERR_MISSING_DEVICE_NAME;
    if ((type && !typeNumber && !parameters->lpstrDeviceType) ||
        (element && !elementNumber && !parameters->lpstrElementName) ||
        ((flags & MCI_OPEN_ALIAS) && !parameters->lpstrAlias)) return MCIERR_NULL_PARAMETER_BLOCK;

    if (!type) // The type would follow from the file's extension, but none is registered.
        return *parameters->lpstrElementName ? MCIERR_EXTENSION_NOT_FOUND : MCIERR_FILENAME_REQUIRED;
    if (typeNumber) {
        WORD number = (WORD)(DWORD_PTR)parameters->lpstrDeviceType; // The next word is an ordinal.
        BOOL standard = number >= MCI_DEVTYPE_FIRST && number <= MCI_DEVTYPE_LAST;
        if (!standard && number < MCI_DEVTYPE_FIRST_USER) return MCIERR_BAD_INTEGER;
    } else if (!*parameters->lpstrDeviceType) {
        return MCIERR_INVALID_DEVICE_NAME;
    }
    return MCIERR_DEVICE_NOT_INSTALLED;
}

static MCIERROR close_all(DWORD flags, const void *parameters)
{
    if (flags & ~(DWORD)CommonFlags) return MCIERR_UNRECOGNIZED_KEYWORD;
    return finish(flags, parameters); // There is nothing to close.
}

MCIERROR WINAPI mciSendCommandA(MCIDEVICEID device, UINT message, DWORD_PTR options, DWORD_PTR parameters)
{
    DWORD flags = (DWORD)options; // All MCI flags are in the low half.
    if (message < DRV_MCI_FIRST || message > MCI_LAST) return MCIERR_UNRECOGNIZED_COMMAND;
    if (message == MCI_OPEN) return open_device(flags, (const MCI_OPEN_PARMSA *)parameters);
    if (message == MCI_SYSINFO) return system_info(device, flags, (const MCI_SYSINFO_PARMSA *)parameters);
    if (device != MCI_ALL_DEVICE_ID) return MCIERR_INVALID_DEVICE_ID; // Before what its driver would check.
    return message == MCI_CLOSE ? close_all(flags, (const void *)parameters) : MCIERR_CANNOT_USE_ALL;
}
