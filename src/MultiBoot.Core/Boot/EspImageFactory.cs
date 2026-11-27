using System.Text;
using MultiBoot.Core.Fat;

namespace MultiBoot.Core.Boot;

public sealed record BootloaderStamp(string BundleVersion, string Scheme, DateTime Installed)
{
    public const string FileName = "MBOOT.VER";

    public string Serialize() =>
        $"MultiBoot-Bootloader={BundleVersion}\nScheme={Scheme}\nInstalled={Installed:yyyy-MM-ddTHH:mm:ss}\n";

    public static BootloaderStamp? Parse(byte[]? data)
    {
        if (data is null) return null;
        var kv = Encoding.ASCII.GetString(data).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('=', 2)).Where(p => p.Length == 2)
            .ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);
        if (!kv.TryGetValue("MultiBoot-Bootloader", out var v)) return null;
        DateTime.TryParse(kv.GetValueOrDefault("Installed"), out var when);
        return new BootloaderStamp(v, kv.GetValueOrDefault("Scheme") ?? "?", when);
    }
}

/// <summary>Assembles the complete ESP filesystem image: bundle files + generated grub.cfg + version stamp.</summary>
public static class EspImageFactory
{
    public const string GrubCfgPath = "grub/grub.cfg";

    public static byte[] Build(BootBundle bundle, long partitionBytes, uint partitionStartLba, string schemeName,
                               string grubCfg, DateTime? now = null)
    {
        var ts = now ?? DateTime.Now;
        var fat = new FatImageBuilder("MBOOT-EFI", timestamp: ts) { HiddenSectors = partitionStartLba };

        foreach (var (path, data) in bundle.EspFiles.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (path.Equals(GrubCfgPath, StringComparison.OrdinalIgnoreCase) || path.Equals(BootloaderStamp.FileName, StringComparison.OrdinalIgnoreCase))
                continue; // always generated
            fat.AddFile(path, data);
        }
        fat.AddFile(GrubCfgPath, Encoding.UTF8.GetBytes(grubCfg));
        fat.AddFile($"{WindowsIsoHook.EspDir}/winpeshl.ini", Encoding.ASCII.GetBytes(WindowsIsoHook.WinpeshlIni));
        fat.AddFile($"{WindowsIsoHook.EspDir}/mbsetup.cmd", Encoding.ASCII.GetBytes(WindowsIsoHook.MbSetupCmd));
        fat.AddFile(BootloaderStamp.FileName, Encoding.ASCII.GetBytes(new BootloaderStamp(bundle.Version, schemeName, ts).Serialize()));
        return fat.Build(partitionBytes);
    }
}
