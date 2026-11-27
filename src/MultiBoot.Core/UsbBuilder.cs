using System.Diagnostics;
using MultiBoot.Core.Boot;
using MultiBoot.Core.Copy;
using MultiBoot.Core.Disk;
using MultiBoot.Core.Fat;
using MultiBoot.Core.Iso;
using MultiBoot.Core.WinSetup;

namespace MultiBoot.Core;

public sealed record BuildOptions
{
    public TargetScheme Scheme { get; init; } = TargetScheme.Gpt;
    public DataFileSystem FileSystem { get; init; } = DataFileSystem.ExFat;
    public int EspMiB { get; init; } = 32;
    /// <summary>Data partition cluster size in bytes; 0 = Windows default.</summary>
    public int ClusterSize { get; init; }
    public string DataLabel { get; init; } = "MULTIBOOT";
    public GrubMenuOptions Menu { get; init; } = new();
    public bool VerifyCopies { get; init; } = true;
    public bool DryRun { get; init; } = true;
    /// <summary>Test-only: accept an attached VHD/VHDX as target (see DriveSafetyPolicy). Not exposed in the GUI.</summary>
    public bool AllowVhdForTesting { get; init; }
    /// <summary>Per-ISO Windows Setup answer files, keyed by source ISO path (case-insensitive). Only applied to Windows ISOs.</summary>
    public IReadOnlyDictionary<string, UnattendOptions> Unattend { get; init; } = new Dictionary<string, UnattendOptions>(StringComparer.OrdinalIgnoreCase);
}

public sealed record InstalledBootloader(BootloaderStamp? Stamp, TargetScheme Scheme, long EspOffset, long EspLength);

/// <summary>High-level flows: create a fresh multiboot stick, update only its bootloader, detect what is installed.</summary>
public static class UsbBuilder
{
    public static readonly string[] DataFolders = ["Windows", "Linux", "Utilities", "Antivirus", "persistence"];

    // ------------------------------------------------------------------ create

    public static async Task CreateAsync(DiskInfo disk, BuildOptions o, BootBundle bundle, IReadOnlyList<string> isoFiles,
        Action<string> log, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        string grubCfg = GrubConfigGenerator.GenerateDynamic(o.Menu with { DataVolumeLabel = o.DataLabel });

        if (o.DryRun)
        {
            var dry = DiskPartitioner.Apply(disk, o.Scheme, o.FileSystem, o.EspMiB, dryRun: true, log, o.AllowVhdForTesting);
            var esp = EspImageFactory.Build(bundle, dry.Plan.Boot.Length, (uint)(dry.Plan.Boot.StartOffset / disk.BytesPerSector), o.Scheme.ToString(), grubCfg);
            log($"[dry-run] ESP image built in memory: {esp.Length:N0} bytes. {bundle.Describe()}");
            if (o.Scheme == TargetScheme.Mbr && !bundle.SupportsBios) log("[dry-run] WARNING: bundle has no BIOS boot files — legacy BIOS boot will not work.");
            long isoBytes = isoFiles.Sum(f => new FileInfo(f).Length);
            log($"[dry-run] Would copy {isoFiles.Count} image(s), {DiskInfo.FormatSize(isoBytes)} " +
                (isoBytes > dry.Plan.Data.Length ? "— DOES NOT FIT" : $"of {DiskInfo.FormatSize(dry.Plan.Data.Length)} available"));
            return;
        }

        long totalIso = isoFiles.Sum(f => new FileInfo(f).Length);
        // 1. Partition table
        var result = DiskPartitioner.Apply(disk, o.Scheme, o.FileSystem, o.EspMiB, dryRun: false, log, o.AllowVhdForTesting);
        var plan = result.Plan;
        if (totalIso > plan.Data.Length) throw new InvalidOperationException("Selected images do not fit on the data partition");
        progress?.Report(0.02);

        // 2. ESP + BIOS boot code
        WriteBootArea(disk, plan.Scheme, plan.Data.StartOffset, plan.Boot.StartOffset, plan.Boot.Length, bundle, grubCfg, log);
        progress?.Report(0.05);

        // 3. Format the data partition
        string volume = await WaitForVolumeAsync(disk.Number, plan.Data.StartOffset, TimeSpan.FromSeconds(30), ct);
        VolumeFormatter.Format(volume, o.FileSystem, o.DataLabel, o.ClusterSize, null, log, disk.RemovableMedia);
        log($"Data partition formatted ({o.FileSystem}, label {o.DataLabel}).");
        progress?.Report(0.08);

        // 4. Folders + ISOs
        string root = await WaitForVolumeAsync(disk.Number, plan.Data.StartOffset, TimeSpan.FromSeconds(30), ct);
        foreach (var d in DataFolders) Directory.CreateDirectory(Path.Combine(root, d));
        WindowsIsoHook.EnsureGrubEnv(root, log);
        await CopyImagesAsync(root, isoFiles, o.VerifyCopies, log, p => progress?.Report(0.08 + 0.92 * p), ct, o.Unattend);
        RemoveEspDriveLetters(disk.Number, plan.Boot.StartOffset, log);
        progress?.Report(1);
        log("Done. The drive is ready.");
    }

    /// <summary>Copies images into category folders of an already-prepared data partition (also used for "add ISOs later").</summary>
    public static async Task CopyImagesAsync(string dataRoot, IReadOnlyList<string> isoFiles, bool verify, Action<string> log,
        Action<double>? overall = null, CancellationToken ct = default, IReadOnlyDictionary<string, UnattendOptions>? unattend = null)
    {
        long total = Math.Max(1, isoFiles.Sum(f => new FileInfo(f).Length)), done = 0;
        foreach (var src in isoFiles)
        {
            ct.ThrowIfCancellationRequested();
            var info = TryInspect(src);
            string folder = FolderFor(src, info);
            string dst = Path.Combine(dataRoot, folder, Path.GetFileName(src));
            log($"Copying {Path.GetFileName(src)} → {folder}/ …");
            long baseDone = done;
            var sw = Stopwatch.StartNew();
            var r = await IsoCopier.CopyAsync(src, dst, verify,
                new InlineProgress<CopyProgress>(p => overall?.Invoke((double)(baseDone + p.BytesCopied) / total)), ct);
            done += r.Bytes;
            log($"  {DiskInfo.FormatSize(r.Bytes)} in {sw.Elapsed:mm\\:ss} ({r.Bytes / 1e6 / Math.Max(0.001, sw.Elapsed.TotalSeconds):0.0} MB/s), SHA-256 {r.SourceSha256[..16]}…" +
                (verify ? (r.Verified ? " verified ✓" : " VERIFY FAILED ✗") : ""));
            if (verify && !r.Verified) throw new IOException($"Verification failed for {dst}");

            if (unattend is not null && unattend.TryGetValue(src, out var ua) && !ua.IsEmpty)
            {
                if (info?.Family != OsFamily.Windows) log($"  Ignoring Windows options for {Path.GetFileName(src)}: not a Windows ISO");
                else AutounattendGenerator.WriteSidecar(dst, ua, info.Arch == CpuArch.Unknown ? CpuArch.X64 : info.Arch, m => log("  " + m));
            }
        }
    }

    private static IsoInfo? TryInspect(string path)
    {
        try { return path.EndsWith(".iso", StringComparison.OrdinalIgnoreCase) ? IsoInspector.Inspect(path) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    private static string FolderFor(string isoPath, IsoInfo? info) => info?.Family switch
    {
        OsFamily.Windows => "Windows",
        OsFamily.Linux => "Linux",
        _ => "Utilities",
    };

    // ------------------------------------------------------------------ update bootloader only

    /// <summary>Rewrites only the ESP (and MBR boot code on MBR disks). Partition 1 and its ISOs are not touched.</summary>
    public static InstalledBootloader UpdateBootloader(DiskInfo selected, BootBundle bundle, GrubMenuOptions menu, bool dryRun, Action<string> log, bool allowVhdForTesting = false)
    {
        var fresh = DiskEnumerator.Refresh(selected.Number, allowVhdForTesting) ?? throw new InvalidOperationException("Disk disappeared");
        if (!fresh.Verdict.Allowed) throw new InvalidOperationException($"Not an allowed target: {fresh.Verdict.Reason}");
        if (fresh.Disk.Fingerprint != selected.Fingerprint) throw new InvalidOperationException("The drive changed since it was selected. Refresh and select again.");

        var existing = Detect(fresh.Disk) ?? throw new InvalidOperationException(
            "This drive does not have a MultiBoot layout (data partition + ESP at the end). Use full create instead.");
        if (existing.Stamp is null)
            log("WARNING: ESP has no MultiBoot version stamp — it will be replaced.");

        long dataStart = ReadLayout(fresh.Disk).Partitions[0].StartOffset;
        string grubCfg = GrubConfigGenerator.GenerateDynamic(menu);
        log($"Installed: {existing.Stamp?.BundleVersion ?? "unknown"} → new: {bundle.Version} ({existing.Scheme}, ESP {DiskInfo.FormatSize(existing.EspLength)})");

        if (dryRun)
        {
            var img = EspImageFactory.Build(bundle, existing.EspLength, (uint)(existing.EspOffset / fresh.Disk.BytesPerSector), existing.Scheme.ToString(), grubCfg);
            log($"[dry-run] New ESP image {img.Length:N0} bytes would be written at offset {existing.EspOffset:N0}. Data partition untouched.");
            return existing;
        }

        WriteBootArea(fresh.Disk, existing.Scheme, dataStart, existing.EspOffset, existing.EspLength, bundle, grubCfg, log);
        RemoveEspDriveLetters(fresh.Disk.Number, existing.EspOffset, log);
        // Sticks created before the Windows hook existed have no grubenv yet.
        var dataVol = DiskEnumerator.EnumerateVolumes().FirstOrDefault(v => v.Extents.Any(e => e.DiskNumber == fresh.Disk.Number && e.StartingOffset == dataStart));
        if (dataVol is not null) WindowsIsoHook.EnsureGrubEnv(dataVol.VolumeGuidPath, log);
        else log("WARNING: data partition not mounted; could not check MultiBoot/grubenv (needed for Windows ISOs).");
        log("Bootloader updated. ISOs on the data partition were not touched.");
        return Detect(fresh.Disk)!;
    }

    // ------------------------------------------------------------------ shared

    private static void WriteBootArea(DiskInfo disk, TargetScheme scheme, long dataStart, long espOffset, long espLength,
                                      BootBundle bundle, string grubCfg, Action<string> log)
    {
        var espImage = EspImageFactory.Build(bundle, espLength, (uint)(espOffset / disk.BytesPerSector), scheme.ToString(), grubCfg);

        // Windows creates the ESP's volume device asynchronously after a new partition table. If it appears while we
        // write, the FAT driver mounts it and marks it dirty (writes to the FAT) — seen on a real USB stick. So wait
        // for it, lock + dismount it, and keep the lock until the read-back verification is done.
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline &&
               !DiskEnumerator.EnumerateVolumes().Any(v => v.Extents.Any(e => e.DiskNumber == disk.Number && e.StartingOffset == espOffset)))
            Thread.Sleep(250);

        using (VolumeLocker.LockRange(disk.Number, espOffset, espLength, log))
        using (var raw = RawDisk.OpenWrite(disk))
        {
            raw.AllowWrite(espOffset, espLength);
            log($"Writing ESP ({DiskInfo.FormatSize(espImage.Length)}, {bundle.Describe()})…");
            raw.Write(espOffset, espImage);

            if (scheme == TargetScheme.Mbr)
            {
                if (!bundle.SupportsBios) { log("No BIOS boot files in bundle — skipping legacy BIOS boot code (UEFI only)."); }
                else if (disk.BytesPerSector != 512) { log("4Kn disk — legacy BIOS boot not supported, skipping MBR boot code."); }
                else
                {
                    raw.AllowWrite(0, dataStart);
                    var mbr = raw.Read(0, 512);
                    var bios = BiosBootInstaller.Prepare(bundle.BiosBootImg!, bundle.BiosCoreImg!, mbr, dataStart);
                    raw.Write(bios.CoreStartSector * 512, bios.CoreImage);
                    raw.Write(0, bios.Mbr);
                    log($"Installed GRUB BIOS boot code (core.img {bios.CoreImage.Length / 512} sectors in the MBR gap).");
                }
            }
            else log("GPT: UEFI boot only (no BIOS boot code).");

            // Verify while the ESP volume is still locked (otherwise Windows may mount and modify it first)
            var back = raw.Read(espOffset, espImage.Length);
            int diff = back.AsSpan().CommonPrefixLength(espImage);
            if (diff < espImage.Length)
                throw new IOException($"ESP read-back verification failed at offset {diff:N0} (sector {diff / 512}) of the boot partition");
        }
        log("ESP verified by read-back.");
    }

    /// <summary>
    /// Removes drive letters Windows assigned to the ESP volume (it does this for MBR 0xEF partitions on removable
    /// and virtual disks). Best effort: Windows may assign a letter again when the stick is plugged into another PC.
    /// </summary>
    public static void RemoveEspDriveLetters(int diskNumber, long espOffset, Action<string> log)
    {
        foreach (var v in DiskEnumerator.EnumerateVolumes().Where(v => v.Extents.Any(e => e.DiskNumber == diskNumber && e.StartingOffset == espOffset)))
        {
            foreach (var mp in v.MountPoints.Where(m => m.Length == 3 && m[1] == ':'))
            {
                if (NativeMethods.DeleteVolumeMountPointW(mp)) log($"Removed drive letter {mp.TrimEnd('\\')} from the boot partition (kept hidden).");
                else log($"Could not remove drive letter {mp} from the boot partition (error {System.Runtime.InteropServices.Marshal.GetLastWin32Error()}).");
            }
        }
    }

    public static (PartitionStyle Style, IReadOnlyList<DriveLayoutSerializer.ExistingPartition> Partitions) ReadLayout(DiskInfo disk)
    {
        using var h = DiskIo.OpenForQuery(disk.DevicePath);
        return DriveLayoutSerializer.ParseDriveLayout(DiskIo.Query(h, NativeMethods.IOCTL_DISK_GET_DRIVE_LAYOUT_EX, null, 4096));
    }

    /// <summary>Recognizes a MultiBoot layout and reads the version stamp from the ESP. Returns null if the layout isn't ours.</summary>
    public static InstalledBootloader? Detect(DiskInfo disk)
    {
        try
        {
            var (style, parts) = ReadLayout(disk);
            var shape = MatchLayout(style, parts);
            if (shape is null) return null;
            var (scheme, esp) = shape.Value;

            BootloaderStamp? stamp = null;
            try
            {
                using var raw = RawDisk.OpenRead(disk);
                var img = raw.Read(esp.StartOffset, (int)esp.Length);
                stamp = BootloaderStamp.Parse(new FatReader(img).TryReadFile(BootloaderStamp.FileName));
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }

            return new InstalledBootloader(stamp, scheme, esp.StartOffset, esp.Length);
        }
        catch (System.ComponentModel.Win32Exception) { return null; }
    }

    /// <summary>Pure shape check: exactly a data partition at 1 MiB followed by a 32–64 MiB ESP.</summary>
    internal static (TargetScheme Scheme, DriveLayoutSerializer.ExistingPartition Esp)? MatchLayout(
        PartitionStyle style, IReadOnlyList<DriveLayoutSerializer.ExistingPartition> parts)
    {
        if (parts.Count != 2) return null;
        var (data, esp) = (parts[0], parts[1]);
        if (data.StartOffset != LayoutPlanner.Alignment) return null;
        if (esp.Length < LayoutPlanner.MinEspMiB << 20 || esp.Length > LayoutPlanner.MaxEspMiB << 20) return null;
        if (esp.StartOffset < data.StartOffset + data.Length) return null;
        return style switch
        {
            PartitionStyle.Gpt when esp.GptType == LayoutPlanner.GptEsp => (TargetScheme.Gpt, esp),
            PartitionStyle.Mbr when esp.MbrType == LayoutPlanner.MbrTypeEfi => (TargetScheme.Mbr, esp),
            _ => null,
        };
    }

    /// <summary>Waits for Windows to surface the volume at the given offset; returns its \\?\Volume{…}\ path.</summary>
    private static async Task<string> WaitForVolumeAsync(int disk, long offset, TimeSpan timeout, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < timeout)
        {
            var v = DiskEnumerator.EnumerateVolumes().FirstOrDefault(v => v.Extents.Any(e => e.DiskNumber == disk && e.StartingOffset == offset));
            if (v is not null) return v.VolumeGuidPath.EndsWith('\\') ? v.VolumeGuidPath : v.VolumeGuidPath + "\\";
            await Task.Delay(500, ct);
        }
        throw new TimeoutException($"Windows did not create a volume for the partition at offset {offset:N0} on disk {disk}");
    }

    private sealed class InlineProgress<T>(Action<T> a) : IProgress<T> { public void Report(T v) => a(v); }
}
