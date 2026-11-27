namespace MultiBoot.Core.Disk;

public sealed record SafetyVerdict(bool Allowed, string Reason)
{
    public static SafetyVerdict Ok() => new(true, "Eligible USB target");
    public static SafetyVerdict Block(string why) => new(false, why);
}

/// <summary>
/// Pure decision logic for which disks may ever be written. Kept free of I/O so it can be unit tested
/// exhaustively. The partitioner re-evaluates this immediately before writing.
/// </summary>
public static class DriveSafetyPolicy
{
    public const long MinimumSizeBytes = 1L << 30; // 1 GiB — smaller than any realistic multi-ISO stick

    /// <param name="protectedDiskNumbers">Disks hosting Windows, the system/boot volume, or this program.</param>
    /// <param name="allowVhdForTesting">
    /// Test-only (CLI flag): additionally accept VHD/VHDX files attached by Windows (bus type FileBackedVirtual).
    /// Never widens to SATA/NVMe/SCSI/etc., and never overrides the protected-disk rule.
    /// </param>
    public static SafetyVerdict Evaluate(DiskInfo disk, IReadOnlySet<int> protectedDiskNumbers, bool allowVhdForTesting = false)
    {
        if (protectedDiskNumbers.Contains(disk.Number))
            return SafetyVerdict.Block("Hosts Windows, the boot volume, or this application");

        bool vhdOk = allowVhdForTesting && disk.BusType == StorageBusType.FileBackedVirtual;
        if (disk.BusType != StorageBusType.Usb && !vhdOk)
            return SafetyVerdict.Block($"Bus type {disk.BusType} is not USB — internal drives are never offered");

        if (disk.SizeBytes <= 0)
            return SafetyVerdict.Block("No media / size unknown (card reader without card?)");

        if (disk.SizeBytes < MinimumSizeBytes)
            return SafetyVerdict.Block($"Smaller than {DiskInfo.FormatSize(MinimumSizeBytes)}");

        return SafetyVerdict.Ok();
    }
}
