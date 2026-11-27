using System.Buffers.Binary;
using System.Text;

namespace MultiBoot.Core.Disk;

public readonly record struct DiskExtent(int DiskNumber, long StartingOffset, long Length);

public sealed record VolumeInfo(string VolumeGuidPath, IReadOnlyList<DiskExtent> Extents, IReadOnlyList<string> MountPoints)
{
    public IReadOnlyList<int> DiskNumbers => Extents.Select(e => e.DiskNumber).Distinct().ToList();
}

public sealed record EnumeratedDisk(DiskInfo Disk, SafetyVerdict Verdict);

/// <summary>Enumerates physical disks via IOCTLs (no WMI dependency) and classifies them with <see cref="DriveSafetyPolicy"/>.</summary>
public static class DiskEnumerator
{
    private const int MaxPhysicalDrives = 64;

    /// <summary>All disks with their verdicts. UI should only offer entries where <c>Verdict.Allowed</c>.</summary>
    public static IReadOnlyList<EnumeratedDisk> EnumerateAll(bool allowVhdForTesting = false)
    {
        var volumes = EnumerateVolumes();
        var protectedDisks = GetProtectedDiskNumbers(volumes);
        var result = new List<EnumeratedDisk>();

        for (int n = 0; n < MaxPhysicalDrives; n++)
        {
            DiskInfo? disk = TryQueryDisk(n, volumes);
            if (disk is null) continue;
            result.Add(new EnumeratedDisk(disk, DriveSafetyPolicy.Evaluate(disk, protectedDisks, allowVhdForTesting)));
        }
        return result;
    }

    public static IReadOnlyList<DiskInfo> EnumerateEligibleUsb() =>
        EnumerateAll().Where(d => d.Verdict.Allowed).Select(d => d.Disk).ToList();

    /// <summary>Re-reads one disk and re-applies the safety policy. Used right before any destructive operation.</summary>
    public static EnumeratedDisk? Refresh(int diskNumber, bool allowVhdForTesting = false)
    {
        var volumes = EnumerateVolumes();
        var disk = TryQueryDisk(diskNumber, volumes);
        return disk is null ? null : new EnumeratedDisk(disk, DriveSafetyPolicy.Evaluate(disk, GetProtectedDiskNumbers(volumes), allowVhdForTesting));
    }

    internal static DiskInfo? TryQueryDisk(int number, IReadOnlyList<VolumeInfo> volumes)
    {
        string path = $@"\\.\PhysicalDrive{number}";
        try
        {
            using var h = DiskIo.OpenForQuery(path);

            // STORAGE_PROPERTY_QUERY { PropertyId = StorageDeviceProperty(0), QueryType = PropertyStandardQuery(0) }
            byte[] query = new byte[12];
            var desc = ParseDeviceDescriptor(DiskIo.Query(h, NativeMethods.IOCTL_STORAGE_QUERY_PROPERTY, query, 1024));

            long size = 0; int sector = 512;
            try
            {
                var geo = DiskIo.Query(h, NativeMethods.IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, null, 256);
                (sector, size) = ParseGeometryEx(geo);
            }
            catch (System.ComponentModel.Win32Exception) { /* no media */ }

            PartitionStyle style = PartitionStyle.Unknown; int partCount = 0;
            try
            {
                var layout = DiskIo.Query(h, NativeMethods.IOCTL_DISK_GET_DRIVE_LAYOUT_EX, null, 4096);
                style = (PartitionStyle)BinaryPrimitives.ReadInt32LittleEndian(layout);
                partCount = CountUsedPartitions(layout);
            }
            catch (System.ComponentModel.Win32Exception) { }

            var mounts = volumes.Where(v => v.DiskNumbers.Contains(number)).SelectMany(v => v.MountPoints).ToList();

            return new DiskInfo
            {
                Number = number,
                BusType = desc.BusType,
                RemovableMedia = desc.Removable,
                Vendor = desc.Vendor,
                Product = desc.Product,
                Revision = desc.Revision,
                Serial = desc.Serial,
                SizeBytes = size,
                BytesPerSector = sector,
                PartitionStyle = style,
                PartitionCount = partCount,
                MountPoints = mounts,
            };
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null; // drive number not present
        }
    }

    internal readonly record struct DeviceDescriptor(StorageBusType BusType, bool Removable, string Vendor, string Product, string Revision, string Serial);

    /// <summary>Parses STORAGE_DEVICE_DESCRIPTOR.</summary>
    internal static DeviceDescriptor ParseDeviceDescriptor(ReadOnlySpan<byte> b)
    {
        if (b.Length < 32) throw new ArgumentException("STORAGE_DEVICE_DESCRIPTOR too short");
        bool removable = b[10] != 0;
        int vendorOff = BinaryPrimitives.ReadInt32LittleEndian(b[12..]);
        int productOff = BinaryPrimitives.ReadInt32LittleEndian(b[16..]);
        int revOff = BinaryPrimitives.ReadInt32LittleEndian(b[20..]);
        int serialOff = BinaryPrimitives.ReadInt32LittleEndian(b[24..]);
        var bus = (StorageBusType)BinaryPrimitives.ReadInt32LittleEndian(b[28..]);
        return new DeviceDescriptor(bus, removable, AnsiZ(b, vendorOff), AnsiZ(b, productOff), AnsiZ(b, revOff), AnsiZ(b, serialOff));
    }

    /// <summary>Parses DISK_GEOMETRY_EX → (BytesPerSector, DiskSize).</summary>
    internal static (int BytesPerSector, long DiskSize) ParseGeometryEx(ReadOnlySpan<byte> b) =>
        (BinaryPrimitives.ReadInt32LittleEndian(b[20..]), BinaryPrimitives.ReadInt64LittleEndian(b[24..]));

    private static int CountUsedPartitions(ReadOnlySpan<byte> layout)
    {
        int count = BinaryPrimitives.ReadInt32LittleEndian(layout[4..]);
        int used = 0;
        for (int i = 0; i < count; i++)
        {
            int off = DriveLayoutSerializer.HeaderSize + i * DriveLayoutSerializer.EntrySize;
            if (off + DriveLayoutSerializer.EntrySize > layout.Length) break;
            long len = BinaryPrimitives.ReadInt64LittleEndian(layout[(off + 16)..]);
            if (len > 0) used++;
        }
        return used;
    }

    private static string AnsiZ(ReadOnlySpan<byte> b, int offset)
    {
        if (offset <= 0 || offset >= b.Length) return "";
        int end = b[offset..].IndexOf((byte)0);
        var slice = end < 0 ? b[offset..] : b.Slice(offset, end);
        return Encoding.ASCII.GetString(slice).Trim();
    }

    // ---- volumes ----

    public static IReadOnlyList<VolumeInfo> EnumerateVolumes()
    {
        var list = new List<VolumeInfo>();
        var sb = new StringBuilder(1024);
        IntPtr find = NativeMethods.FindFirstVolumeW(sb, sb.Capacity);
        if (find == NativeMethods.INVALID_HANDLE_VALUE) return list;
        try
        {
            do
            {
                string guidPath = sb.ToString(); // \\?\Volume{...}\
                list.Add(new VolumeInfo(guidPath, GetVolumeExtents(guidPath), GetMountPoints(guidPath)));
                sb.Clear();
            } while (NativeMethods.FindNextVolumeW(find, sb, sb.Capacity));
        }
        finally { NativeMethods.FindVolumeClose(find); }
        return list;
    }

    internal static IReadOnlyList<DiskExtent> GetVolumeExtents(string volumeGuidPath)
    {
        try
        {
            using var h = DiskIo.OpenForQuery(volumeGuidPath.TrimEnd('\\'));
            var b = DiskIo.Query(h, NativeMethods.IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, 256);
            return ParseExtents(b);
        }
        catch (System.ComponentModel.Win32Exception) { return []; }
    }

    /// <summary>Parses VOLUME_DISK_EXTENTS (DISK_EXTENT = { DWORD DiskNumber; LARGE_INTEGER StartingOffset; LARGE_INTEGER ExtentLength }).</summary>
    internal static IReadOnlyList<DiskExtent> ParseExtents(ReadOnlySpan<byte> b)
    {
        int n = BinaryPrimitives.ReadInt32LittleEndian(b);
        var list = new List<DiskExtent>();
        for (int i = 0; i < n; i++)
        {
            int off = 8 + i * 24;
            if (off + 24 > b.Length) break;
            list.Add(new DiskExtent(BinaryPrimitives.ReadInt32LittleEndian(b[off..]),
                BinaryPrimitives.ReadInt64LittleEndian(b[(off + 8)..]), BinaryPrimitives.ReadInt64LittleEndian(b[(off + 16)..])));
        }
        return list;
    }

    /// <summary>Parses VOLUME_DISK_EXTENTS → distinct disk numbers.</summary>
    internal static IReadOnlyList<int> ParseDiskExtents(ReadOnlySpan<byte> b)
    {
        int n = BinaryPrimitives.ReadInt32LittleEndian(b);
        var disks = new List<int>();
        for (int i = 0; i < n; i++)
        {
            int off = 8 + i * 24;
            if (off + 4 > b.Length) break;
            int d = BinaryPrimitives.ReadInt32LittleEndian(b[off..]);
            if (!disks.Contains(d)) disks.Add(d);
        }
        return disks;
    }

    private static IReadOnlyList<string> GetMountPoints(string volumeGuidPath)
    {
        var buf = new char[1024];
        if (!NativeMethods.GetVolumePathNamesForVolumeNameW(volumeGuidPath, buf, buf.Length, out int len) || len <= 1)
            return [];
        return new string(buf, 0, len).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    }

    /// <summary>Disks that must never be touched: the Windows/system volume's disk(s) and the disk this program runs from.</summary>
    public static IReadOnlySet<int> GetProtectedDiskNumbers(IReadOnlyList<VolumeInfo> volumes)
    {
        var set = new HashSet<int>();
        string[] criticalPaths =
        [
            Path.GetPathRoot(Environment.SystemDirectory) ?? "C:\\",
            Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) ?? "C:\\",
            Path.GetPathRoot(AppContext.BaseDirectory) ?? "",
        ];
        foreach (var root in criticalPaths.Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var v in volumes)
                if (v.MountPoints.Any(m => string.Equals(m, root, StringComparison.OrdinalIgnoreCase)))
                    set.UnionWith(v.DiskNumbers);
        }
        // If we failed to resolve the system disk at all, protect disk 0 as a last-resort guard.
        if (set.Count == 0) set.Add(0);
        return set;
    }
}
