using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MultiBoot.Core.Disk;

/// <summary>Raw Win32 declarations. Higher-level code should go through <see cref="DiskIo"/>.</summary>
internal static class NativeMethods
{
    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;
    public const uint FILE_SHARE_READ = 0x1;
    public const uint FILE_SHARE_WRITE = 0x2;
    public const uint OPEN_EXISTING = 3;
    public const uint FILE_FLAG_NO_BUFFERING = 0x20000000;
    public const uint FILE_FLAG_WRITE_THROUGH = 0x80000000;

    // Storage / disk IOCTLs (winioctl.h)
    public const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
    public const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x002D1080;
    public const uint IOCTL_DISK_GET_DRIVE_GEOMETRY_EX = 0x000700A0;
    public const uint IOCTL_DISK_GET_DRIVE_LAYOUT_EX = 0x00070050;
    public const uint IOCTL_DISK_SET_DRIVE_LAYOUT_EX = 0x0007C054;
    public const uint IOCTL_DISK_CREATE_DISK = 0x0007C058;
    public const uint IOCTL_DISK_DELETE_DRIVE_LAYOUT = 0x0007C100;
    public const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070140;
    public const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;

    // Volume FSCTLs
    public const uint FSCTL_LOCK_VOLUME = 0x00090018;
    public const uint FSCTL_UNLOCK_VOLUME = 0x0009001C;
    public const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;
    public const uint FSCTL_ALLOW_EXTENDED_DASD_IO = 0x00090083;

    public const int ERROR_NO_MORE_FILES = 18;
    public const int ERROR_MORE_DATA = 234;
    public const int ERROR_INSUFFICIENT_BUFFER = 122;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFileW(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes,
        uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        byte[]? lpInBuffer, int nInBufferSize,
        byte[]? lpOutBuffer, int nOutBufferSize,
        out int lpBytesReturned, IntPtr lpOverlapped);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr FindFirstVolumeW(StringBuilder lpszVolumeName, int cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindNextVolumeW(IntPtr hFindVolume, StringBuilder lpszVolumeName, int cchBufferLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool FindVolumeClose(IntPtr hFindVolume);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetVolumePathNamesForVolumeNameW(
        string lpszVolumeName, char[] lpszVolumePathNames, int cchBufferLength, out int lpcchReturnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeleteVolumeMountPointW(string lpszVolumeMountPoint);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetVolumeMountPointW(string lpszVolumeMountPoint, string lpszVolumeName);

    public static readonly IntPtr INVALID_HANDLE_VALUE = new(-1);
}

/// <summary>Thin, exception-throwing wrappers around DeviceIoControl.</summary>
internal static class DiskIo
{
    public static SafeFileHandle Open(string path, bool write)
    {
        uint access = NativeMethods.GENERIC_READ | (write ? NativeMethods.GENERIC_WRITE : 0);
        var h = NativeMethods.CreateFileW(path, access,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero, NativeMethods.OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateFile({path}) failed");
        return h;
    }

    /// <summary>Opens for query only (access 0) — works without admin for most IOCTLs.</summary>
    public static SafeFileHandle OpenForQuery(string path)
    {
        var h = NativeMethods.CreateFileW(path, 0,
            NativeMethods.FILE_SHARE_READ | NativeMethods.FILE_SHARE_WRITE,
            IntPtr.Zero, NativeMethods.OPEN_EXISTING, 0, IntPtr.Zero);
        if (h.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateFile({path}) failed");
        return h;
    }

    public static byte[] Query(SafeFileHandle h, uint ioctl, byte[]? input = null, int initialSize = 4096)
    {
        int size = initialSize;
        for (int attempt = 0; attempt < 6; attempt++, size *= 4)
        {
            var output = new byte[size];
            if (NativeMethods.DeviceIoControl(h, ioctl, input, input?.Length ?? 0, output, output.Length, out int returned, IntPtr.Zero))
                return output.AsSpan(0, returned).ToArray();
            int err = Marshal.GetLastWin32Error();
            if (err != NativeMethods.ERROR_INSUFFICIENT_BUFFER && err != NativeMethods.ERROR_MORE_DATA)
                throw new Win32Exception(err, $"DeviceIoControl(0x{ioctl:X8}) failed");
        }
        throw new InvalidOperationException($"DeviceIoControl(0x{ioctl:X8}) output buffer kept growing");
    }

    public static void Control(SafeFileHandle h, uint ioctl, byte[]? input = null)
    {
        if (!NativeMethods.DeviceIoControl(h, ioctl, input, input?.Length ?? 0, null, 0, out _, IntPtr.Zero))
        {
            int err = Marshal.GetLastWin32Error();
            throw new Win32Exception(err, $"DeviceIoControl(0x{ioctl:X8}) failed: {new Win32Exception(err).Message} (error {err})");
        }
    }

    public static bool TryControl(SafeFileHandle h, uint ioctl, out int error)
    {
        bool ok = NativeMethods.DeviceIoControl(h, ioctl, null, 0, null, 0, out _, IntPtr.Zero);
        error = ok ? 0 : Marshal.GetLastWin32Error();
        return ok;
    }
}
