/*
 * mbmount.exe — attach an ISO file as a read-only virtual DVD drive (WinPE helper for MultiBoot).
 *
 * WinPE (Windows Setup's boot.wim) has no PowerShell/.NET, and diskpart's "attach vdisk" rejects .iso files.
 * This calls the Virtual Disk API directly, exactly like Mount-DiskImage:
 *   OpenVirtualDisk(type = ISO, access = READ) + AttachVirtualDisk(READ_ONLY | PERMANENT_LIFETIME)
 * PERMANENT_LIFETIME keeps the ISO attached after this process exits, so Windows Setup can use it.
 *
 * Usage:  mbmount.exe <path-to-iso>
 * Exit:   0 attached, 1 usage, 2 virtdisk.dll unavailable, 3 open failed, 4 attach failed
 *
 * Build (WSL):  x86_64-w64-mingw32-gcc -municode -Os -s -o mbmount.exe mbmount.c
 * virtdisk.dll is loaded at run time so a WinPE without it fails with a clear message, not a loader error.
 */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdio.h>

typedef struct { ULONG DeviceId; GUID VendorId; } MB_VIRTUAL_STORAGE_TYPE;
typedef struct { DWORD Version; ULONG Reserved; } MB_ATTACH_PARAMETERS_V1;

#define MB_STORAGE_TYPE_DEVICE_ISO      1
#define MB_DISK_ACCESS_READ             0x000d0000
#define MB_OPEN_FLAG_NONE               0
#define MB_ATTACH_FLAG_READ_ONLY        0x00000001
#define MB_ATTACH_FLAG_PERMANENT_LIFETIME 0x00000004

static const GUID MB_VENDOR_MICROSOFT = { 0xec984aec, 0xa0f9, 0x47e9, { 0x90, 0x1f, 0x71, 0x41, 0x5a, 0x66, 0x34, 0x5b } };

typedef DWORD (WINAPI *OpenVirtualDisk_t)(MB_VIRTUAL_STORAGE_TYPE *, PCWSTR, DWORD, DWORD, void *, HANDLE *);
typedef DWORD (WINAPI *AttachVirtualDisk_t)(HANDLE, PSECURITY_DESCRIPTOR, DWORD, ULONG, void *, LPOVERLAPPED);

static void print_error(const wchar_t *what, DWORD err)
{
    wchar_t *msg = NULL;
    FormatMessageW(FORMAT_MESSAGE_ALLOCATE_BUFFER | FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS,
                   NULL, err, 0, (LPWSTR)&msg, 0, NULL);
    fwprintf(stderr, L"mbmount: %ls failed: %lu %ls\n", what, err, msg ? msg : L"");
    if (msg) LocalFree(msg);
}

int wmain(int argc, wchar_t **argv)
{
    if (argc != 2) {
        fwprintf(stderr, L"usage: mbmount <path-to-iso>\n");
        return 1;
    }

    HMODULE vd = LoadLibraryW(L"virtdisk.dll");
    OpenVirtualDisk_t pOpen = vd ? (OpenVirtualDisk_t)(void *)GetProcAddress(vd, "OpenVirtualDisk") : NULL;
    AttachVirtualDisk_t pAttach = vd ? (AttachVirtualDisk_t)(void *)GetProcAddress(vd, "AttachVirtualDisk") : NULL;
    if (!pOpen || !pAttach) {
        print_error(L"loading virtdisk.dll", GetLastError());
        return 2;
    }

    MB_VIRTUAL_STORAGE_TYPE type = { MB_STORAGE_TYPE_DEVICE_ISO, MB_VENDOR_MICROSOFT };
    HANDLE h = NULL;
    DWORD rc = pOpen(&type, argv[1], MB_DISK_ACCESS_READ, MB_OPEN_FLAG_NONE, NULL, &h);
    if (rc != ERROR_SUCCESS) {
        print_error(L"OpenVirtualDisk", rc);
        return 3;
    }

    MB_ATTACH_PARAMETERS_V1 params = { 1, 0 };
    rc = pAttach(h, NULL, MB_ATTACH_FLAG_READ_ONLY | MB_ATTACH_FLAG_PERMANENT_LIFETIME, 0, &params, NULL);
    CloseHandle(h);
    if (rc != ERROR_SUCCESS) {
        print_error(L"AttachVirtualDisk", rc);
        return 4;
    }

    wprintf(L"mbmount: attached %ls\n", argv[1]);
    return 0;
}
