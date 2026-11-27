using MultiBoot.Core.Iso;

namespace MultiBoot.Core.Tests;

public class IsoInspectorTests
{
    [Fact]
    public void Windows11_iso_is_detected_as_client_x64_with_udf()
    {
        var iso = new FakeIso { VolumeId = "CCCOMA_X64FRE_EN-US_DV9", Udf = true }
            .With("SOURCES/BOOT.WIM", "SOURCES/INSTALL.WIM", "BOOTMGR", "EFI/BOOT/BOOTX64.EFI").Build();
        var info = IsoInspector.Inspect(iso);
        Assert.True(info.HasIso9660);
        Assert.True(info.HasUdf);
        Assert.Equal("CCCOMA_X64FRE_EN-US_DV9", info.VolumeId);
        Assert.Equal(OsFamily.Windows, info.Family);
        Assert.Equal(Distro.WindowsClient, info.Distro);
        Assert.Equal(CpuArch.X64, info.Arch);
    }

    [Fact]
    public void WinPE_has_boot_wim_but_no_install_image()
    {
        var info = IsoInspector.Inspect(new FakeIso { VolumeId = "HIRENS" }.With("SOURCES/BOOT.WIM", "EFI/BOOT/BOOTX64.EFI").Build());
        Assert.Equal(Distro.WinPE, info.Distro);
        Assert.Equal(CpuArch.X64, info.Arch); // from EFI loader; label has no arch
    }

    [Fact]
    public void Windows_server_by_label()
    {
        var info = IsoInspector.Inspect(new FakeIso { VolumeId = "SSS_X64FREE_EN-US_DV9" }.With("SOURCES/BOOT.WIM", "SOURCES/INSTALL.WIM").Build());
        Assert.Equal(Distro.WindowsServer, info.Distro);
    }

    [Fact]
    public void Windows_arm64_by_label()
    {
        var info = IsoInspector.Inspect(new FakeIso { VolumeId = "CCCOMA_A64FRE_EN-US_DV9" }.With("SOURCES/BOOT.WIM", "SOURCES/INSTALL.WIM").Build());
        Assert.Equal(CpuArch.Arm64, info.Arch);
    }

    [Theory]
    [InlineData("Ubuntu 24.04.1 LTS amd64", new[] { "CASPER/", "EFI/BOOT/BOOTX64.EFI" }, Distro.Ubuntu, CpuArch.X64)]
    [InlineData("Linux Mint 22 Cinnamon 64-bit", new[] { "CASPER/" }, Distro.Mint, CpuArch.X64)]
    [InlineData("d-live 12.7.0 gn amd64", new[] { "LIVE/" }, Distro.Debian, CpuArch.X64)]
    [InlineData("Kali Live", new[] { "LIVE/", "EFI/BOOT/BOOTX64.EFI" }, Distro.Kali, CpuArch.X64)]
    [InlineData("Fedora-WS-Live-41-1-4", new[] { "LIVEOS/", "IMAGES/PXEBOOT/", "EFI/BOOT/BOOTX64.EFI" }, Distro.Fedora, CpuArch.X64)]
    [InlineData("ARCH_202411", new[] { "ARCH/" }, Distro.Arch, CpuArch.Unknown)]
    [InlineData("openSUSE-Tumbleweed-KDE-Live", new[] { "BOOT/X86_64/LOADER/", "LIVEOS/" }, Distro.OpenSuse, CpuArch.X64)]
    public void Linux_distros_are_detected(string label, string[] paths, Distro distro, CpuArch arch)
    {
        var info = IsoInspector.Inspect(new FakeIso { VolumeId = label }.With(paths).Build());
        Assert.Equal(OsFamily.Linux, info.Family);
        Assert.Equal(distro, info.Distro);
        Assert.Equal(arch, info.Arch);
    }

    [Fact]
    public void Directory_vs_file_is_respected()
    {
        // A *file* named CASPER must not look like the casper directory.
        var info = IsoInspector.Inspect(new FakeIso { VolumeId = "X" }.With("CASPER").Build());
        Assert.Equal(Distro.Unknown, info.Distro);
    }

    [Fact]
    public void Non_iso_data_is_unknown_and_does_not_throw()
    {
        var info = IsoInspector.Inspect(new MemoryStream(new byte[64 * 1024]));
        Assert.False(info.HasIso9660);
        Assert.Equal(OsFamily.Unknown, info.Family);
    }

    [Fact]
    public void Truncated_stream_does_not_throw()
    {
        var info = IsoInspector.Inspect(new MemoryStream(new byte[100]));
        Assert.False(info.HasIso9660);
    }
}
