using System.Security.Cryptography;

namespace MultiBoot.Core.Disk;

public sealed record PartitionResult(bool DryRun, LayoutPlan Plan, string Summary);

/// <summary>
/// Writes a fresh partition table to a USB disk. Every call re-validates the target against
/// <see cref="DriveSafetyPolicy"/> and the fingerprint captured when the user picked the drive.
/// Formatting the new partitions (exFAT/NTFS + FAT ESP) and staging bootloaders are separate steps.
/// </summary>
public static class DiskPartitioner
{
    public static PartitionResult Apply(DiskInfo selected, TargetScheme scheme, DataFileSystem fs, int espMiB,
                                        bool dryRun, Action<string>? log = null, bool allowVhdForTesting = false)
    {
        log ??= _ => { };

        // 1. TOCTOU guard: re-read the disk and make sure it is still the same eligible USB device.
        var fresh = DiskEnumerator.Refresh(selected.Number, allowVhdForTesting)
            ?? throw new InvalidOperationException($"Disk {selected.Number} disappeared");
        if (!fresh.Verdict.Allowed)
            throw new InvalidOperationException($"Disk {selected.Number} is not an allowed target: {fresh.Verdict.Reason}");
        if (fresh.Disk.Fingerprint != selected.Fingerprint)
            throw new InvalidOperationException("The drive changed since it was selected (unplugged/swapped?). Refresh and select again.");

        var plan = LayoutPlanner.Plan(fresh.Disk.SizeBytes, fresh.Disk.BytesPerSector, scheme, fs, espMiB);
        uint signature = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4)) | 1u; // never 0
        var diskId = Guid.NewGuid();
        var createDisk = DriveLayoutSerializer.BuildCreateDisk(scheme, signature, diskId);
        var layout = DriveLayoutSerializer.BuildDriveLayout(plan, signature, diskId);

        string summary = $"Target: {fresh.Disk.DisplayName}\n{plan.Describe()}\n" +
                         $"CREATE_DISK {createDisk.Length} bytes, DRIVE_LAYOUT_INFORMATION_EX {layout.Length} bytes";

        if (dryRun)
        {
            log("[dry-run] No changes written.");
            log(summary);
            return new PartitionResult(true, plan, summary);
        }

        log("Locking volumes…");
        var lateLocks = new List<VolumeLocker>();
        try
        {
        using (VolumeLocker.LockAll(selected.Number, log))
        using (var disk = DiskIo.Open(fresh.Disk.DevicePath, write: true))
        {
            log("Clearing old partition table…");
            DiskIo.TryControl(disk, NativeMethods.IOCTL_DISK_DELETE_DRIVE_LAYOUT, out _); // fails harmlessly on RAW disks
            DiskIo.TryControl(disk, NativeMethods.IOCTL_DISK_UPDATE_PROPERTIES, out _);
            // Zero the first and last MiB (old MBR/GPT headers, backup GPT, stale boot-partition boot sectors), as Rufus
            // does. Re-partitioning a stick that still carried our previous layout failed with ERROR_NOT_SUPPORTED (50).
            WipeDiskEnds(disk, fresh.Disk, log);
            DiskIo.TryControl(disk, NativeMethods.IOCTL_DISK_UPDATE_PROPERTIES, out _);

            log($"Creating {scheme} disk…");
            DiskIo.Control(disk, NativeMethods.IOCTL_DISK_CREATE_DISK, createDisk);
            DiskIo.TryControl(disk, NativeMethods.IOCTL_DISK_UPDATE_PROPERTIES, out _); // refresh before SET (as Rufus does)

            log("Writing partition layout…");
            // On a real USB stick Windows may surface/mount volumes for the old layout in between: retry, re-locking them.
            for (int attempt = 1; ; attempt++)
            {
                try { DiskIo.Control(disk, NativeMethods.IOCTL_DISK_SET_DRIVE_LAYOUT_EX, layout); break; }
                catch (System.ComponentModel.Win32Exception ex) when (attempt < 4)
                {
                    log($"Set layout attempt {attempt} failed: {ex.Message} — re-locking volumes and retrying");
                    lateLocks.Add(VolumeLocker.LockAll(selected.Number, log));
                    Thread.Sleep(1000);
                    DiskIo.TryControl(disk, NativeMethods.IOCTL_DISK_UPDATE_PROPERTIES, out _);
                }
            }

            DiskIo.Control(disk, NativeMethods.IOCTL_DISK_UPDATE_PROPERTIES);
        }
        }
        finally { foreach (var l in lateLocks) l.Dispose(); }
        log("Partition table written.");
        return new PartitionResult(false, plan, summary);
    }

    internal const long WipeBytes = 1L << 20;

    /// <summary>Byte ranges zeroed before a new layout: the first and the last MiB of the disk (sector-aligned).</summary>
    internal static (long Offset, int Length)[] WipeRanges(long diskSize, int sectorSize)
    {
        long tail = (diskSize - WipeBytes) / sectorSize * sectorSize;
        return tail <= WipeBytes ? [(0, (int)Math.Min(diskSize, 2 * WipeBytes))] : [(0, (int)WipeBytes), (tail, (int)(diskSize - tail))];
    }

    private static void WipeDiskEnds(Microsoft.Win32.SafeHandles.SafeFileHandle disk, DiskInfo info, Action<string> log)
    {
        foreach (var (offset, length) in WipeRanges(info.SizeBytes, info.BytesPerSector))
        {
            try { RandomAccess.Write(disk, new byte[length], offset); }
            catch (IOException ex) { throw new IOException($"Could not clear {length:N0} bytes at offset {offset:N0}: {ex.Message}", ex); }
        }
        log("Cleared the first and last MiB of the disk.");
    }
}
