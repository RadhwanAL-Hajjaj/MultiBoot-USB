using System.Text;
using MultiBoot.Core.Boot;
using MultiBoot.Core.Fat;

namespace MultiBoot.Core.Tests;

public class WindowsHookTests
{
    [Fact]
    public void Empty_grubenv_matches_grub_editenv_format()
    {
        var env = WindowsIsoHook.EmptyGrubEnv();
        Assert.Equal(1024, env.Length);
        Assert.StartsWith("# GRUB Environment Block\n", Encoding.ASCII.GetString(env));
        Assert.All(env.AsSpan(25).ToArray(), b => Assert.Equal((byte)'#', b));
    }

    [Fact]
    public void EnsureGrubEnv_creates_once_and_keeps_existing()
    {
        string root = Path.Combine(Path.GetTempPath(), "mbenv_" + Guid.NewGuid().ToString("N"));
        try
        {
            WindowsIsoHook.EnsureGrubEnv(root);
            string f = Path.Combine(root, "MultiBoot", "grubenv");
            Assert.Equal(1024, new FileInfo(f).Length);
            // GRUB rewrites it in place; a later EnsureGrubEnv must not clobber GRUB's content
            var written = WindowsIsoHook.EmptyGrubEnv();
            Encoding.ASCII.GetBytes("# GRUB Environment Block\nmb_iso=/Windows/a.iso\n").CopyTo(written, 0);
            File.WriteAllBytes(f, written);
            WindowsIsoHook.EnsureGrubEnv(root);
            Assert.Equal(written, File.ReadAllBytes(f));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void Scripts_use_crlf_and_reference_each_other()
    {
        Assert.DoesNotContain("\r\r", WindowsIsoHook.MbSetupCmd);
        Assert.DoesNotMatch("[^\r]\n", WindowsIsoHook.MbSetupCmd);
        Assert.Contains(@"System32\mbsetup.cmd", WindowsIsoHook.WinpeshlIni);
        Assert.StartsWith("[LaunchApps]\r\n", WindowsIsoHook.WinpeshlIni);
        var cmd = WindowsIsoHook.MbSetupCmd;
        Assert.Contains(@"\MultiBoot\grubenv", cmd);
        Assert.Contains("\"%%a\"==\"mb_iso\"", cmd);
        Assert.Contains("%MBM% \"%DATA%%ISO%\"", cmd);
        Assert.Contains("set MBM=mbmount32.exe", cmd);
        Assert.DoesNotContain("diskpart", cmd); // found in Hyper-V: diskpart rejects .iso ("The parameter is incorrect")
        Assert.Contains("wpeinit", cmd);
        Assert.Contains(@"sources\install.wim", cmd);
    }

    [Fact]
    public void Esp_contains_winpe_hook_files()
    {
        var bundle = new BootBundle { Version = "t", EspFiles = new Dictionary<string, byte[]> { ["EFI/BOOT/BOOTX64.EFI"] = [1] } };
        var r = new FatReader(EspImageFactory.Build(bundle, 32 << 20, 0, "Gpt", "x"));
        Assert.Equal(WindowsIsoHook.WinpeshlIni, Encoding.ASCII.GetString(r.TryReadFile("winpe/winpeshl.ini")!));
        Assert.Equal(WindowsIsoHook.MbSetupCmd, Encoding.ASCII.GetString(r.TryReadFile("winpe/mbsetup.cmd")!));
    }

    [Fact]
    public void Dynamic_cfg_hands_off_iso_and_injects_hook()
    {
        var cfg = GrubConfigGenerator.GenerateDynamic();
        Assert.Contains("save_env -f ($isopart)/MultiBoot/grubenv mb_iso", cfg);
        // Found in QEMU: \efi\boot\bootx64.efi on Microsoft ISOs is the "Press any key" CD stub, never bootmgfw.
        // (The generic non-Windows fallback may chainload it, but it must never be handed to wimboot as bootmgfw.)
        Assert.DoesNotContain("newc:bootmgfw.efi:(loop)/efi/boot/bootx64.efi", cfg);
        Assert.Contains("initrd newc:bcd:(loop)/efi/microsoft/boot/bcd", cfg); // wimboot extracts bootmgfw.efi from boot.wim
        Assert.Equal(3, CountOf(cfg, "newc:winpeshl.ini:($root)/winpe/winpeshl.ini newc:mbsetup.cmd:($root)/winpe/mbsetup.cmd newc:mbmount.exe:($root)/winpe/mbmount.exe newc:mbmount32.exe:($root)/winpe/mbmount32.exe")); // EFI + BIOS
    }

    private static int CountOf(string s, string sub) => (s.Length - s.Replace(sub, "").Length) / sub.Length;
}
