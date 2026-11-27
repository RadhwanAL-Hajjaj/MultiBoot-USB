using System.Buffers.Binary;
using System.Text;

namespace MultiBoot.Core.Iso;

public enum OsFamily { Unknown, Windows, Linux, Utility }
public enum CpuArch { Unknown, X64, X86, Arm64 }

public enum Distro
{
    Unknown,
    // Windows
    WindowsClient, WindowsServer, WinPE, Windows7,
    // Linux
    Ubuntu, Mint, Debian, Kali, Fedora, Arch, OpenSuse,
}

public sealed record IsoInfo
{
    public string VolumeId { get; init; } = "";
    public string SystemId { get; init; } = "";
    public bool HasIso9660 { get; init; }
    public bool HasUdf { get; init; }
    public OsFamily Family { get; init; }
    public Distro Distro { get; init; }
    public CpuArch Arch { get; init; }
    /// <summary>Upper-cased paths found while probing, e.g. "SOURCES/BOOT.WIM".</summary>
    public IReadOnlyList<string> Markers { get; init; } = [];

    public string DisplayName => Distro switch
    {
        Distro.WindowsClient => "Windows 10/11",
        Distro.WindowsServer => "Windows Server",
        Distro.Windows7 => "Windows 7",
        Distro.WinPE => "WinPE",
        Distro.OpenSuse => "openSUSE",
        Distro.Unknown => VolumeId.Length > 0 ? VolumeId : "Unknown image",
        _ => Distro.ToString(),
    } + (Arch != CpuArch.Unknown ? $" ({Arch.ToString().ToLowerInvariant()})" : "");
}

/// <summary>
/// Reads the ISO9660 Primary Volume Descriptor and UDF Volume Recognition Sequence, walks a few well-known
/// directories, and classifies the image. Only reads a handful of 2 KiB sectors — cheap on multi-GB ISOs.
/// </summary>
public static class IsoInspector
{
    public const int SectorSize = 2048;
    private const int VdStartSector = 16;

    // Paths we probe for (directories end with '/').
    private static readonly string[] Probes =
    [
        "SOURCES/BOOT.WIM", "SOURCES/INSTALL.WIM", "SOURCES/INSTALL.ESD", "SOURCES/INSTALL.SWM", "BOOTMGR",
        "EFI/BOOT/BOOTX64.EFI", "EFI/BOOT/BOOTIA32.EFI", "EFI/BOOT/BOOTAA64.EFI",
        "CASPER/", "LIVE/", "ARCH/", "LIVEOS/", "IMAGES/PXEBOOT/", "BOOT/X86_64/LOADER/", "INSTALL.AMD/", "ISOLINUX/",
    ];

    public static IsoInfo Inspect(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, SectorSize, FileOptions.RandomAccess);
        return Inspect(fs);
    }

    public static IsoInfo Inspect(Stream s)
    {
        string volumeId = "", systemId = "";
        bool iso = false, udf = false;
        uint rootLba = 0, rootLen = 0;

        // Walk volume descriptors: ISO9660 ("CD001") and UDF VRS ("BEA01"/"NSR02"/"NSR03"/"TEA01").
        var sector = new byte[SectorSize];
        for (int i = VdStartSector; i < VdStartSector + 64; i++)
        {
            if (!ReadSector(s, i, sector)) break;
            string ident = Encoding.ASCII.GetString(sector, 1, 5);
            if (ident is "NSR02" or "NSR03") udf = true;
            if (ident == "CD001")
            {
                byte type = sector[0];
                if (type == 1 && !iso)
                {
                    iso = true;
                    systemId = DString(sector, 8, 32);
                    volumeId = DString(sector, 40, 32);
                    rootLba = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 2));
                    rootLen = BinaryPrimitives.ReadUInt32LittleEndian(sector.AsSpan(156 + 10));
                }
                if (type == 255) { /* terminator — UDF VRS may follow, keep scanning */ }
            }
            else if (ident is not ("BEA01" or "NSR02" or "NSR03" or "TEA01" or "BOOT2" or "CDW02"))
            {
                if (iso || udf) break; // past the descriptor area
            }
        }

        var markers = new List<string>();
        if (iso && rootLba != 0)
        {
            foreach (var probe in Probes)
                if (Exists(s, rootLba, rootLen, probe)) markers.Add(probe);
        }
        // Microsoft ISOs keep only a README in the ISO9660 tree; their real content is UDF-only.
        if (udf && UdfReader.TryOpen(s) is { } udfFs)
        {
            foreach (var probe in Probes)
                if (!markers.Contains(probe) && udfFs.Exists(probe)) markers.Add(probe);
        }

        var (family, distro) = Classify(volumeId, markers);
        return new IsoInfo
        {
            VolumeId = volumeId,
            SystemId = systemId,
            HasIso9660 = iso,
            HasUdf = udf,
            Family = family,
            Distro = distro,
            Arch = DetectArch(volumeId, markers),
            Markers = markers,
        };
    }

    internal static (OsFamily, Distro) Classify(string label, IReadOnlyList<string> m)
    {
        string l = label.ToUpperInvariant();
        bool Has(string p) => m.Contains(p);

        bool winBoot = Has("SOURCES/BOOT.WIM");
        bool winInstall = Has("SOURCES/INSTALL.WIM") || Has("SOURCES/INSTALL.ESD") || Has("SOURCES/INSTALL.SWM");
        if (winBoot || winInstall)
        {
            if (!winInstall) return (OsFamily.Windows, Distro.WinPE);
            if (l.StartsWith("SSS_") || l.Contains("SERVER") || l.Contains("SRV")) return (OsFamily.Windows, Distro.WindowsServer);
            if (l.StartsWith("GRMC") || l.StartsWith("GSP1RM") || l.Contains("WIN7")) return (OsFamily.Windows, Distro.Windows7);
            return (OsFamily.Windows, Distro.WindowsClient);
        }

        if (Has("CASPER/")) return (OsFamily.Linux, l.Contains("MINT") ? Distro.Mint : Distro.Ubuntu);
        if (Has("ARCH/") || l.StartsWith("ARCH_")) return (OsFamily.Linux, Distro.Arch);
        if (Has("LIVE/") || Has("INSTALL.AMD/"))
            return (OsFamily.Linux, l.Contains("KALI") ? Distro.Kali : Distro.Debian);
        if (Has("BOOT/X86_64/LOADER/") || l.Contains("OPENSUSE") || l.Contains("SLE")) return (OsFamily.Linux, Distro.OpenSuse);
        if (Has("LIVEOS/") || Has("IMAGES/PXEBOOT/") || l.StartsWith("FEDORA")) return (OsFamily.Linux, Distro.Fedora);

        // Label-only fallbacks (e.g. hybrid ISOs whose ISO9660 tree is minimal)
        if (l.Contains("UBUNTU")) return (OsFamily.Linux, Distro.Ubuntu);
        if (l.Contains("DEBIAN")) return (OsFamily.Linux, Distro.Debian);

        return (Has("ISOLINUX/") ? OsFamily.Utility : OsFamily.Unknown, Distro.Unknown);
    }

    internal static CpuArch DetectArch(string label, IReadOnlyList<string> m)
    {
        string l = label.ToUpperInvariant();
        if (l.Contains("ARM64") || l.Contains("AARCH64") || l.Contains("_A64")) return CpuArch.Arm64;
        if (l.Contains("X64") || l.Contains("AMD64") || l.Contains("X86_64") || l.Contains("64-BIT") || l.Contains("64BIT")) return CpuArch.X64;
        if (l.Contains("X86") || l.Contains("I386") || l.Contains("I686") || l.Contains("32-BIT")) return CpuArch.X86;
        if (m.Contains("EFI/BOOT/BOOTX64.EFI") || m.Contains("BOOT/X86_64/LOADER/")) return CpuArch.X64;
        if (m.Contains("EFI/BOOT/BOOTAA64.EFI")) return CpuArch.Arm64;
        if (m.Contains("EFI/BOOT/BOOTIA32.EFI")) return CpuArch.X86;
        return CpuArch.Unknown;
    }

    // ---- ISO9660 directory walking ----

    internal readonly record struct DirEntry(string Name, bool IsDirectory, uint Lba, uint Length);

    private static bool Exists(Stream s, uint dirLba, uint dirLen, string path)
    {
        bool wantDir = path.EndsWith('/');
        var parts = path.TrimEnd('/').Split('/');
        uint lba = dirLba, len = dirLen;
        for (int i = 0; i < parts.Length; i++)
        {
            bool last = i == parts.Length - 1;
            var hit = ReadDirectory(s, lba, len).FirstOrDefault(e => e.Name == parts[i]);
            if (hit.Name is null) return false;
            if (last) return hit.IsDirectory == wantDir;
            if (!hit.IsDirectory) return false;
            (lba, len) = (hit.Lba, hit.Length);
        }
        return false;
    }

    internal static IEnumerable<DirEntry> ReadDirectory(Stream s, uint lba, uint length)
    {
        length = Math.Min(length, 1u << 20); // sanity cap: 1 MiB of directory records
        var buf = new byte[(length + SectorSize - 1) / SectorSize * SectorSize];
        s.Position = (long)lba * SectorSize;
        int read = ReadFully(s, buf);
        int pos = 0;
        while (pos < read)
        {
            byte recLen = buf[pos];
            if (recLen == 0)
            {
                pos = (pos / SectorSize + 1) * SectorSize; // records never straddle sectors; skip padding
                continue;
            }
            if (pos + 33 > read) break;
            uint extent = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos + 2));
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(pos + 10));
            bool dir = (buf[pos + 25] & 0x02) != 0;
            int nameLen = buf[pos + 32];
            if (pos + 33 + nameLen <= read && nameLen > 0)
            {
                if (!(nameLen == 1 && buf[pos + 33] is 0 or 1)) // skip "." and ".."
                {
                    string name = Encoding.ASCII.GetString(buf, pos + 33, nameLen);
                    int semi = name.IndexOf(';');
                    if (semi >= 0) name = name[..semi];
                    name = name.TrimEnd('.').ToUpperInvariant();
                    yield return new DirEntry(name, dir, extent, size);
                }
            }
            pos += recLen;
        }
    }

    private static bool ReadSector(Stream s, long sectorIndex, byte[] buf)
    {
        long off = sectorIndex * SectorSize;
        if (s.CanSeek && off + SectorSize > s.Length) return false;
        s.Position = off;
        return ReadFully(s, buf) == SectorSize;
    }

    private static int ReadFully(Stream s, byte[] buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = s.Read(buf, total, buf.Length - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static string DString(byte[] b, int off, int len) => Encoding.ASCII.GetString(b, off, len).TrimEnd(' ', '\0');
}
