namespace MultiBoot.Core.Boot;

/// <summary>
/// A folder of bootloader binaries shipped next to the app (built by tools/build-bootfiles.ps1):
/// <code>
/// bootfiles/
///   VERSION                 single line, e.g. "1.0.0 grub-2.12 wimboot-2.8.0"
///   esp/                    copied verbatim into the ESP root
///     EFI/BOOT/BOOTX64.EFI  GRUB2 x86_64-efi (or shim, with grubx64.efi + mmx64.efi beside it)
///     EFI/BOOT/BOOTIA32.EFI GRUB2 i386-efi   (optional)
///     EFI/BOOT/BOOTAA64.EFI GRUB2 arm64-efi  (optional)
///     wimboot               iPXE wimboot     (Windows ISOs)
///   bios/boot.img           GRUB2 i386-pc boot.img (512 bytes)   — optional, MBR legacy boot
///   bios/core.img           GRUB2 i386-pc core.img (prefix (,msdos2)/grub)
/// </code>
/// </summary>
public sealed class BootBundle
{
    public required string Version { get; init; }
    /// <summary>ESP-relative path ('/'-separated) → content.</summary>
    public required IReadOnlyDictionary<string, byte[]> EspFiles { get; init; }
    public byte[]? BiosBootImg { get; init; }
    public byte[]? BiosCoreImg { get; init; }

    public bool SupportsUefiX64 => Has("EFI/BOOT/BOOTX64.EFI");
    public bool SupportsUefiIa32 => Has("EFI/BOOT/BOOTIA32.EFI");
    public bool SupportsUefiArm64 => Has("EFI/BOOT/BOOTAA64.EFI");
    public bool SupportsBios => BiosBootImg is not null && BiosCoreImg is not null;
    public bool HasWimboot => Has("wimboot");
    public bool HasShim => Has("EFI/BOOT/grubx64.efi") && Has("EFI/BOOT/mmx64.efi");

    private bool Has(string p) => EspFiles.Keys.Any(k => k.Equals(p, StringComparison.OrdinalIgnoreCase));

    public static string DefaultDirectory => Path.Combine(AppContext.BaseDirectory, "bootfiles");

    public static BootBundle Load(string directory)
    {
        if (!Directory.Exists(directory))
            throw new DirectoryNotFoundException($"Boot files folder not found: {directory}. Run tools/build-bootfiles.ps1.");

        string versionFile = Path.Combine(directory, "VERSION");
        string version = File.Exists(versionFile) ? File.ReadAllText(versionFile).Trim() : "unknown";

        string espDir = Path.Combine(directory, "esp");
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        if (Directory.Exists(espDir))
        {
            foreach (var f in Directory.EnumerateFiles(espDir, "*", SearchOption.AllDirectories))
                files[Path.GetRelativePath(espDir, f).Replace('\\', '/')] = File.ReadAllBytes(f);
        }

        byte[]? Read(string rel) { var p = Path.Combine(directory, rel); return File.Exists(p) ? File.ReadAllBytes(p) : null; }

        var bundle = new BootBundle
        {
            Version = version,
            EspFiles = files,
            BiosBootImg = Read(Path.Combine("bios", "boot.img")),
            BiosCoreImg = Read(Path.Combine("bios", "core.img")),
        };
        bundle.Validate();
        return bundle;
    }

    public void Validate()
    {
        if (!SupportsUefiX64 && !SupportsUefiIa32 && !SupportsUefiArm64 && !SupportsBios)
            throw new InvalidDataException("Boot bundle contains no bootloader (no EFI/BOOT/BOOT*.EFI and no bios/core.img)");
        if (BiosBootImg is { Length: not 512 })
            throw new InvalidDataException($"bios/boot.img must be exactly 512 bytes (got {BiosBootImg.Length})");
        if ((BiosBootImg is null) != (BiosCoreImg is null))
            throw new InvalidDataException("bios/boot.img and bios/core.img must be provided together");
        if (BiosBootImg is { } b && (b[510] != 0x55 || b[511] != 0xAA))
            throw new InvalidDataException("bios/boot.img has no 55AA signature");
    }

    public string Describe() =>
        $"Bootloader bundle {Version}: " + string.Join(", ", new[]
        {
            SupportsUefiX64 ? "UEFI x64" : null, SupportsUefiIa32 ? "UEFI ia32" : null, SupportsUefiArm64 ? "UEFI arm64" : null,
            SupportsBios ? "BIOS" : null, HasWimboot ? "wimboot" : null, HasShim ? "Secure Boot shim" : null,
        }.Where(s => s is not null));
}
