namespace MultiBoot.Core.Disk;

public enum TargetScheme { Gpt, Mbr }
public enum DataFileSystem { ExFat, Ntfs }
public enum PartitionRole { Data, BootEsp }

public sealed record PlannedPartition(
    int Number, PartitionRole Role, long StartOffset, long Length,
    byte MbrType, bool MbrActive, Guid GptType, ulong GptAttributes, string GptName)
{
    public long EndOffset => StartOffset + Length;
}

public sealed record LayoutPlan(
    TargetScheme Scheme, long DiskSize, int BytesPerSector, DataFileSystem DataFs,
    IReadOnlyList<PlannedPartition> Partitions)
{
    public PlannedPartition Data => Partitions.Single(p => p.Role == PartitionRole.Data);
    public PlannedPartition Boot => Partitions.Single(p => p.Role == PartitionRole.BootEsp);

    public string Describe() =>
        $"{Scheme} layout on {DiskInfo.FormatSize(DiskSize)} ({BytesPerSector}-byte sectors):\n" +
        string.Join("\n", Partitions.Select(p =>
            $"  #{p.Number} {p.Role,-7} start={p.StartOffset,15:N0}  length={p.Length,15:N0} ({DiskInfo.FormatSize(p.Length)})" +
            (Scheme == TargetScheme.Mbr ? $"  type=0x{p.MbrType:X2}{(p.MbrActive ? " active" : "")}" : $"  type={p.GptType}  attr=0x{p.GptAttributes:X16}")));
}

/// <summary>
/// Computes the Ventoy-style two-partition layout: a large data partition first (holds raw ISOs),
/// and a small FAT ESP at the end of the disk (holds GRUB2, UEFI:NTFS/exFAT drivers, wimboot, shim).
/// Pure arithmetic — no I/O.
/// </summary>
public static class LayoutPlanner
{
    public const long Alignment = 1L << 20; // 1 MiB
    public const int MinEspMiB = 32, MaxEspMiB = 64;
    private const long MbrMaxSectors = 0xFFFFFFFFL;

    public static readonly Guid GptBasicData = new("EBD0A0A2-B9E5-4433-87C0-68B6B72699C7");
    public static readonly Guid GptEsp = new("C12A7328-F81F-11D2-BA4B-00A0C93EC93B");

    // GPT attribute bits
    public const ulong GptAttrPlatformRequired = 0x0000000000000001;
    public const ulong GptAttrNoDriveLetter = 0x8000000000000000;
    public const ulong GptAttrHidden = 0x4000000000000000;

    public const byte MbrTypeNtfsExFat = 0x07;
    public const byte MbrTypeEfi = 0xEF;

    public static LayoutPlan Plan(long diskSize, int bytesPerSector, TargetScheme scheme, DataFileSystem fs, int espMiB = MinEspMiB)
    {
        if (bytesPerSector is not (512 or 4096))
            throw new ArgumentOutOfRangeException(nameof(bytesPerSector), "Only 512 and 4096-byte sectors are supported");
        if (espMiB is < MinEspMiB or > MaxEspMiB)
            throw new ArgumentOutOfRangeException(nameof(espMiB), $"ESP must be {MinEspMiB}–{MaxEspMiB} MiB");
        if (diskSize < DriveSafetyPolicy.MinimumSizeBytes)
            throw new ArgumentOutOfRangeException(nameof(diskSize), "Disk too small");

        long usableEnd;
        if (scheme == TargetScheme.Mbr)
        {
            long maxBytes = MbrMaxSectors * bytesPerSector;
            if (diskSize > maxBytes)
                throw new InvalidOperationException($"MBR cannot address more than {DiskInfo.FormatSize(maxBytes)}; use GPT for this drive");
            usableEnd = diskSize;
        }
        else
        {
            // Backup GPT: 128 entries * 128 bytes + 1 header sector at the end of the disk.
            long backupBytes = 128 * 128 + bytesPerSector;
            usableEnd = diskSize - backupBytes;
        }

        long espLen = espMiB * (1L << 20);
        long espStart = AlignDown(usableEnd - espLen, Alignment);
        long dataStart = Alignment;
        long dataLen = espStart - dataStart;

        var data = new PlannedPartition(1, PartitionRole.Data, dataStart, dataLen,
            MbrTypeNtfsExFat, MbrActive: false, GptBasicData, 0, "MULTIBOOT");

        var esp = scheme == TargetScheme.Mbr
            ? new PlannedPartition(2, PartitionRole.BootEsp, espStart, espLen, MbrTypeEfi, MbrActive: true, Guid.Empty, 0, "")
            : new PlannedPartition(2, PartitionRole.BootEsp, espStart, espLen, 0, false, GptEsp,
                GptAttrPlatformRequired | GptAttrNoDriveLetter | GptAttrHidden, "MBOOT-EFI");

        return new LayoutPlan(scheme, diskSize, bytesPerSector, fs, [data, esp]);
    }

    public static long AlignDown(long v, long a) => v / a * a;
}
