using MultiBoot.Core;
using MultiBoot.Core.Boot;
using MultiBoot.Core.Disk;
using MultiBoot.Core.WinSetup;

// multiboot list [--allow-vhd-for-testing]
// multiboot create  --disk N [--scheme gpt|mbr] [--fs exfat|ntfs] [--esp 32|64] [--iso FILE]... [--write] [--no-verify] [--allow-vhd-for-testing]
// multiboot update-bootloader --disk N [--write] [--allow-vhd-for-testing]
// multiboot detect --disk N
// Everything is a dry run unless --write is given. Requires an elevated prompt for anything beyond "list".

static void Log(string s) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {s}");

var a = args.ToList();
if (a.Count == 0 || a[0] is "-h" or "--help") { PrintHelp(); return 1; }
string cmd = a[0];
bool Flag(string f) => a.Contains(f);
string? Opt(string o) { int i = a.IndexOf(o); return i >= 0 && i + 1 < a.Count ? a[i + 1] : null; }
List<string> Opts(string o) => a.Select((v, i) => (v, i)).Where(t => t.v == o && t.i + 1 < a.Count).Select(t => a[t.i + 1]).ToList();
bool allowVhd = Flag("--allow-vhd-for-testing");

UnattendOptions WinOptions() => new()
{
    BypassHardwareChecks = Flag("--win-bypass-checks"),
    BypassOnlineAccount = Flag("--win-no-online-account"),
    LocalAccountName = Opt("--win-local-user"),
    MinimalPrivacy = Flag("--win-privacy"),
    Locale = Opt("--win-locale"),
    InputLocale = Opt("--win-keyboard"),
    TimeZone = Opt("--win-timezone"),
};

try
{
    switch (cmd)
    {
        case "list":
            foreach (var d in DiskEnumerator.EnumerateAll(allowVhd))
                Console.WriteLine($"{(d.Verdict.Allowed ? "OK  " : "--  ")} {d.Disk.DisplayName}  bus={d.Disk.BusType}  {(d.Verdict.Allowed ? "" : d.Verdict.Reason)}");
            return 0;

        case "inspect":
            foreach (var f in a.Skip(1))
            {
                var i = MultiBoot.Core.Iso.IsoInspector.Inspect(f);
                Console.WriteLine($"{Path.GetFileName(f)}: {i.DisplayName} family={i.Family} label='{i.VolumeId}' iso9660={i.HasIso9660} udf={i.HasUdf} markers=[{string.Join(", ", i.Markers)}]");
            }
            return 0;

        case "diag-format":
        {
            // Destructive diagnostics: reformats the data partition (offset 1 MiB) of a MultiBoot drive several ways.
            var disk = Pick(int.Parse(Opt("--disk") ?? throw new ArgumentException("--disk required")), allowVhd);
            if (!Flag("--write")) { Log("diag-format reformats the data partition; pass --write to run it."); return 1; }
            var vol = DiskEnumerator.EnumerateVolumes().FirstOrDefault(v => v.Extents.Any(e => e.DiskNumber == disk.Number && e.StartingOffset == LayoutPlanner.Alignment))
                      ?? throw new InvalidOperationException("No volume at the data partition offset");
            string guid = vol.VolumeGuidPath.EndsWith('\\') ? vol.VolumeGuidPath : vol.VolumeGuidPath + "\\";
            Log($"Data volume {guid}, mount points: {string.Join(" ", vol.MountPoints)}");

            void Try(string name, string path, string fs, int media, bool quick = true)
            {
                var (ok, trace) = VolumeFormatter.DiagnoseFormatEx(path, fs, "MULTIBOOT", media, quick);
                Log($"{(ok ? "OK  " : "FAIL")} {name,-34} path={path} fs={fs} media=0x{media:X2} → {trace}");
            }
            Try("guid+slash exFAT fixed", guid, "exFAT", 0x0C);
            Try("guid+slash EXFAT fixed", guid, "EXFAT", 0x0C);
            Try("guid no-slash exFAT fixed", guid.TrimEnd('\\'), "exFAT", 0x0C);
            Try("guid+slash exFAT removable", guid, "exFAT", 0x0B);
            Try("guid+slash NTFS fixed", guid, "NTFS", 0x0C);
            Try("guid+slash FAT32 fixed", guid, "FAT32", 0x0C);

            // Drive-letter variants: temporarily mount on a free letter if the volume has none.
            string? letter = vol.MountPoints.FirstOrDefault(m => m.Length == 3);
            bool temp = false;
            if (letter is null)
            {
                var used = DriveInfo.GetDrives().Select(d => d.Name[0]).ToHashSet();
                char free = "TUVWXYZ".First(c => !used.Contains(c));
                letter = $"{free}:\\";
                temp = MultiBootNative.Mount(letter, guid);
                Log(temp ? $"Temporarily mounted on {letter}" : $"Could not mount on {letter}");
            }
            if (letter is not null)
            {
                Try("letter exFAT fixed", letter, "exFAT", 0x0C);
                Try("letter exFAT removable", letter, "exFAT", 0x0B);
                Try("letter-no-slash exFAT fixed", letter.TrimEnd('\\'), "exFAT", 0x0C);
            }
            if (temp) MultiBootNative.Unmount(letter!);

            Thread.Sleep(5000);
            Try("guid+slash exFAT fixed (after 5s)", guid, "exFAT", 0x0C);
            return 0;
        }

        case "set-unattend":
        {
            // multiboot set-unattend --data E:\ --iso Windows/x.iso [--win-* ...]   (no --win-* flags = remove)
            string data = Opt("--data") ?? throw new ArgumentException("--data <data partition root> required");
            string rel = Opt("--iso") ?? throw new ArgumentException("--iso <path relative to the data partition> required");
            if (!File.Exists(Path.Combine(data, "MultiBoot", "grubenv")))
                throw new InvalidOperationException($"{data} is not a MultiBoot data partition (no MultiBoot\\grubenv)");
            string iso = Path.Combine(data, rel.Replace('/', '\\').TrimStart('\\'));
            var info = MultiBoot.Core.Iso.IsoInspector.Inspect(iso);
            if (info.Family != MultiBoot.Core.Iso.OsFamily.Windows) throw new InvalidOperationException($"{rel} is not a Windows ISO ({info.DisplayName})");
            AutounattendGenerator.WriteSidecar(iso, WinOptions(), info.Arch == MultiBoot.Core.Iso.CpuArch.Unknown ? MultiBoot.Core.Iso.CpuArch.X64 : info.Arch, Log);
            return 0;
        }

        case "detect":
        {
            var disk = Pick(int.Parse(Opt("--disk") ?? throw new ArgumentException("--disk required")), allowVhd);
            var info = UsbBuilder.Detect(disk);
            Console.WriteLine(info is null ? "Not a MultiBoot drive."
                : $"MultiBoot {info.Scheme}, ESP at {info.EspOffset:N0} ({info.EspLength >> 20} MiB), version {info.Stamp?.BundleVersion ?? "unknown"}");
            return 0;
        }

        case "create":
        {
            var disk = Pick(int.Parse(Opt("--disk") ?? throw new ArgumentException("--disk required")), allowVhd);
            var o = new BuildOptions
            {
                Scheme = (Opt("--scheme") ?? "gpt").ToLowerInvariant() == "mbr" ? TargetScheme.Mbr : TargetScheme.Gpt,
                FileSystem = (Opt("--fs") ?? "exfat").ToLowerInvariant() == "ntfs" ? DataFileSystem.Ntfs : DataFileSystem.ExFat,
                EspMiB = int.Parse(Opt("--esp") ?? "32"),
                VerifyCopies = !Flag("--no-verify"),
                DryRun = !Flag("--write"),
                AllowVhdForTesting = allowVhd,
                Unattend = WinOptions() is { IsEmpty: false } w
                    ? Opts("--iso").ToDictionary(i => i, _ => w, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, UnattendOptions>(),
            };
            var bundle = BootBundle.Load(Opt("--bundle") ?? BootBundle.DefaultDirectory);
            Log($"Target: {disk.DisplayName} ({disk.BusType}); {(o.DryRun ? "DRY RUN" : "WRITING")}");
            await UsbBuilder.CreateAsync(disk, o, bundle, Opts("--iso"), Log);
            return 0;
        }

        case "update-bootloader":
        {
            var disk = Pick(int.Parse(Opt("--disk") ?? throw new ArgumentException("--disk required")), allowVhd);
            var bundle = BootBundle.Load(Opt("--bundle") ?? BootBundle.DefaultDirectory);
            UsbBuilder.UpdateBootloader(disk, bundle, new GrubMenuOptions(), dryRun: !Flag("--write"), Log, allowVhd);
            return 0;
        }

        default:
            PrintHelp();
            return 1;
    }
}
catch (Exception ex)
{
    Log("ERROR: " + ex.Message);
    return 2;
}

DiskInfo Pick(int number, bool allowVhd)
{
    var e = DiskEnumerator.Refresh(number, allowVhd) ?? throw new InvalidOperationException($"Disk {number} not found");
    if (!e.Verdict.Allowed) throw new InvalidOperationException($"Disk {number} refused: {e.Verdict.Reason}");
    // Belt and braces for scripted runs: abort unless the disk is on exactly the expected bus.
    if (Opt("--require-bus") is { } bus && !string.Equals(e.Disk.BusType.ToString(), bus, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException($"Disk {number} is on bus {e.Disk.BusType}, not {bus} — aborting");
    return e.Disk;
}

static void PrintHelp() => Console.WriteLine("""
    multiboot list [--allow-vhd-for-testing]
    multiboot detect --disk N
    multiboot create --disk N [--scheme gpt|mbr] [--fs exfat|ntfs] [--esp 32|64] [--iso FILE]... [--write] [--no-verify]
    multiboot update-bootloader --disk N [--write]
    multiboot set-unattend --data E:\ --iso Windows/x.iso [win options]   (no win options = remove answer file)
    win options (create / set-unattend): --win-bypass-checks --win-no-online-account --win-local-user NAME
                                         --win-privacy --win-locale en-US --win-keyboard 0409:00000409 --win-timezone "UTC"
    All destructive commands are dry runs unless --write is given.
    --allow-vhd-for-testing additionally accepts attached VHD/VHDX files (never internal drives).
    """);

static class MultiBootNative
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool SetVolumeMountPointW(string mountPoint, string volumeName);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool DeleteVolumeMountPointW(string mountPoint);
    public static bool Mount(string letterRoot, string volumeGuidWithSlash) => SetVolumeMountPointW(letterRoot, volumeGuidWithSlash);
    public static bool Unmount(string letterRoot) => DeleteVolumeMountPointW(letterRoot);
}
