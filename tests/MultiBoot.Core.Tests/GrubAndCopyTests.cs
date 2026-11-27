using MultiBoot.Core.Boot;
using MultiBoot.Core.Copy;
using MultiBoot.Core.Iso;

namespace MultiBoot.Core.Tests;

public class GrubConfigGeneratorTests
{
    private static BootEntry E(string path, Distro d, string label = "LBL", OsFamily f = OsFamily.Linux) =>
        new() { RelativePath = path, Info = new IsoInfo { Distro = d, Family = f, VolumeId = label } };

    [Fact]
    public void Ubuntu_uses_casper_iso_scan()
    {
        var cfg = GrubConfigGenerator.Generate([E("Linux/ubuntu-24.04.iso", Distro.Ubuntu)]);
        Assert.Contains("set isofile=\"/Linux/ubuntu-24.04.iso\"", cfg);
        Assert.Contains("loopback loop ($isopart)$isofile", cfg);
        Assert.Contains("boot=casper iso-scan/filename=$isofile", cfg);
        Assert.Contains("submenu \"Linux\"", cfg);
    }

    [Fact]
    public void Debian_and_kali_use_findiso()
    {
        var cfg = GrubConfigGenerator.Generate([E("Linux/kali.iso", Distro.Kali), E("Linux/debian.iso", Distro.Debian)]);
        Assert.Equal(2, CountOf(cfg, "findiso=$isofile"));
    }

    [Fact]
    public void Fedora_uses_cdlabel_with_escaped_spaces()
    {
        var cfg = GrubConfigGenerator.Generate([E("Linux/fedora.iso", Distro.Fedora, "Fedora WS 41")]);
        Assert.Contains(@"root=live:CDLABEL=Fedora\x20WS\x2041", cfg);
    }

    [Fact]
    public void Arch_uses_img_dev_with_data_label()
    {
        var cfg = GrubConfigGenerator.Generate([E("Linux/arch.iso", Distro.Arch)], new GrubMenuOptions { DataVolumeLabel = "MYUSB" });
        Assert.Contains("img_dev=/dev/disk/by-label/MYUSB img_loop=$isofile", cfg);
        Assert.Contains("--label MYUSB", cfg);
    }

    [Fact]
    public void Windows_uses_wimboot_for_both_platforms()
    {
        var cfg = GrubConfigGenerator.Generate([E("Windows/Win11.iso", Distro.WindowsClient, f: OsFamily.Windows)]);
        Assert.Contains("linux ($root)/wimboot", cfg);
        Assert.Contains("linux16 ($root)/wimboot", cfg);
        Assert.Contains("newc:boot.wim:(loop)/sources/boot.wim", cfg);
    }

    [Fact]
    public void Persistence_is_added_for_casper()
    {
        var e = E("Linux/ubuntu.iso", Distro.Ubuntu) with { PersistenceDir = "/persistence/ubuntu" };
        Assert.Contains("persistent persistent-path=/persistence/ubuntu", GrubConfigGenerator.Generate([e]));
    }

    [Fact]
    public void Timeout_and_default_are_emitted()
    {
        var cfg = GrubConfigGenerator.Generate([E("Linux/a.iso", Distro.Ubuntu)], new GrubMenuOptions { TimeoutSeconds = 3, DefaultEntry = 1 });
        Assert.Contains("set timeout=3", cfg);
        Assert.Contains("set default=1", cfg);
    }

    [Fact]
    public void Unknown_images_are_skipped_not_emitted()
    {
        var cfg = GrubConfigGenerator.Generate([E("Utilities/thing.iso", Distro.Unknown, f: OsFamily.Unknown)]);
        Assert.Contains("# Skipped", cfg);
        Assert.DoesNotContain("thing.iso\" {", cfg);
    }

    [Theory]
    [InlineData("Linux/has space.iso")]
    [InlineData("Linux/../../evil.iso")]
    [InlineData("Linux/quo\"te.iso")]
    [InlineData("Linux/$var.iso")]
    public void Unsafe_paths_are_rejected(string path) =>
        Assert.Throws<ArgumentException>(() => GrubConfigGenerator.Generate([E(path, Distro.Ubuntu)]));

    [Fact]
    public void Bad_volume_label_is_rejected() =>
        Assert.Throws<ArgumentException>(() => GrubConfigGenerator.Generate([], new GrubMenuOptions { DataVolumeLabel = "has space" }));

    [Fact]
    public void Output_uses_unix_newlines() =>
        Assert.DoesNotContain("\r", GrubConfigGenerator.Generate([E("Linux/a.iso", Distro.Ubuntu)]));

    private static int CountOf(string s, string sub) => (s.Length - s.Replace(sub, "").Length) / sub.Length;
}

public class IsoCopierTests
{
    [Fact]
    public async Task Copies_and_verifies_sha256()
    {
        string dir = Path.Combine(Path.GetTempPath(), "mbtest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string src = Path.Combine(dir, "a.iso");
            var data = new byte[9 * 1024 * 1024 + 123];
            new Random(42).NextBytes(data);
            await File.WriteAllBytesAsync(src, data);

            var reports = new List<CopyProgress>();
            var result = await IsoCopier.CopyAsync(src, Path.Combine(dir, "out", "a.iso"), verify: true, new SyncProgress(reports.Add));

            Assert.True(result.Verified);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)), result.SourceSha256);
            Assert.Equal(data.Length, result.Bytes);
            Assert.False(File.Exists(Path.Combine(dir, "out", "a.iso.partial")));
            Assert.Equal(data.Length, reports[^1].BytesCopied);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4095)]
    [InlineData(4096)]
    [InlineData(1024 * 1024 + 513)]   // crosses a chunk boundary with an unaligned tail
    [InlineData(3 * 1024 * 1024)]
    public void Unbuffered_hash_matches_for_unaligned_sizes(int size)
    {
        string f = Path.Combine(Path.GetTempPath(), "mbhash_" + Guid.NewGuid().ToString("N"));
        try
        {
            var data = new byte[size];
            new Random(size).NextBytes(data);
            File.WriteAllBytes(f, data);
            Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)), IsoCopier.HashFileUnbuffered(f));
        }
        finally { File.Delete(f); }
    }

    private sealed class SyncProgress(Action<CopyProgress> a) : IProgress<CopyProgress> { public void Report(CopyProgress v) => a(v); }
}
