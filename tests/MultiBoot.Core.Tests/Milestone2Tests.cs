using System.Buffers.Binary;
using System.Text;
using MultiBoot.Core.Boot;
using MultiBoot.Core.Disk;
using MultiBoot.Core.Fat;

namespace MultiBoot.Core.Tests;

public class FatImageTests
{
    private static readonly DateTime T = new(2026, 11, 27, 10, 30, 44);

    [Theory]
    [InlineData(32)]
    [InlineData(64)]
    public void Esp_sizes_are_valid_fat16(int mib)
    {
        var g = FatImageBuilder.ComputeGeometry(mib << 20);
        Assert.InRange(g.ClusterCount, 4085, 65524);
        // FAT must have room for every cluster + 2 reserved entries
        Assert.True(g.FatSectors * 512 / 2 >= g.ClusterCount + 2);
    }

    [Fact]
    public void Boot_sector_fields()
    {
        var img = new FatImageBuilder("MBOOT-EFI", serial: 0x1234ABCD, timestamp: T) { HiddenSectors = 2048 }.AddFile("A.TXT", [1]).Build(32 << 20);
        Assert.Equal(0xEB, img[0]);
        Assert.Equal(512, BinaryPrimitives.ReadUInt16LittleEndian(img.AsSpan(11)));
        Assert.Equal(0, BinaryPrimitives.ReadUInt16LittleEndian(img.AsSpan(19)));       // >65535 sectors → TotSec16 = 0
        Assert.Equal(65536u, BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(32)));
        Assert.Equal(2048u, BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(28)));
        Assert.Equal(0x29, img[38]);
        Assert.Equal(0x1234ABCDu, BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(39)));
        Assert.Equal("FAT16   ", Encoding.ASCII.GetString(img, 54, 8));
        Assert.Equal(0x55, img[510]); Assert.Equal(0xAA, img[511]);
        var r = new FatReader(img);
        Assert.Equal("MBOOT-EFI", r.VolumeLabel);
    }

    [Fact]
    public void Round_trips_files_dirs_and_long_names()
    {
        var rnd = new Random(7);
        byte[] big = new byte[3 * 1024 * 1024 + 17]; rnd.NextBytes(big);
        byte[] efi = new byte[123_456]; rnd.NextBytes(efi);
        var b = new FatImageBuilder(timestamp: T)
            .AddFile("EFI/BOOT/BOOTX64.EFI", efi)
            .AddFile("grub/grub.cfg", Encoding.UTF8.GetBytes("set timeout=5\n"))
            .AddFile("grub/x86_64-efi/part_msdos.mod", big)
            .AddFile("grub/x86_64-efi/part_gpt.mod", [9, 9, 9])
            .AddFile("EMPTY.DAT", [])
            .AddFile("wimboot", [1, 2, 3, 4]);
        var r = new FatReader(b.Build(32 << 20));

        Assert.Equal(efi, r.TryReadFile("/EFI/BOOT/BOOTX64.EFI"));
        Assert.Equal(efi, r.TryReadFile("efi/boot/bootx64.efi"));                    // case-insensitive lookup
        Assert.Equal("set timeout=5\n", Encoding.UTF8.GetString(r.TryReadFile("grub/grub.cfg")!));
        Assert.Equal(big, r.TryReadFile("grub/x86_64-efi/part_msdos.mod"));
        Assert.Equal(new byte[] { 9, 9, 9 }, r.TryReadFile("grub/x86_64-efi/part_gpt.mod"));
        Assert.Equal(Array.Empty<byte>(), r.TryReadFile("EMPTY.DAT"));
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, r.TryReadFile("wimboot"));
        Assert.Null(r.TryReadFile("nope.txt"));

        // long names keep their case; 8.3 uppercase names stay short
        Assert.Contains(r.ListDirectory("/"), e => e.Name == "grub" && e.IsDirectory);
        Assert.Contains(r.ListDirectory("/"), e => e.Name == "EFI" && e.IsDirectory);
        Assert.Contains(r.ListDirectory("/grub/x86_64-efi"), e => e.Name == "part_msdos.mod");
        Assert.Equal(6, r.EnumerateFiles().Count());
    }

    [Fact]
    public void Both_fats_are_identical_and_chains_terminate()
    {
        var img = new FatImageBuilder(timestamp: T).AddFile("A.BIN", new byte[10_000]).Build(32 << 20);
        var r = new FatReader(img);
        int fatBytes = r.FatSectors * 512;
        Assert.True(img.AsSpan(512, fatBytes).SequenceEqual(img.AsSpan(512 + fatBytes, fatBytes)));
        var a = r.ListDirectory("/").Single(e => e.Name == "A.BIN");
        Assert.Equal(5, r.Chain(a.FirstCluster).Count()); // 10,000 bytes / 2 KiB clusters
        Assert.Equal(0xFFF8, r.FatEntryValue(0));
    }

    [Fact]
    public void Subdirectory_dot_entries_point_correctly()
    {
        var img = new FatImageBuilder(timestamp: T).AddFile("D1/D2/F.TXT", [1]).Build(32 << 20);
        var r = new FatReader(img);
        var d1 = r.ListDirectory("/").Single(e => e.Name == "D1");
        var d2 = r.ListDirectory("/D1").Single(e => e.Name == "D2");
        // Read D2's raw cluster: "." → itself, ".." → D1
        var g = FatImageBuilder.ComputeGeometry(32 << 20);
        long off = (g.DataStartSector + (d2.FirstCluster - 2) * 4L) * 512;
        Assert.Equal(".          ", Encoding.ASCII.GetString(img, (int)off, 11));
        Assert.Equal(d2.FirstCluster, BinaryPrimitives.ReadUInt16LittleEndian(img.AsSpan((int)off + 26)));
        Assert.Equal(d1.FirstCluster, BinaryPrimitives.ReadUInt16LittleEndian(img.AsSpan((int)off + 32 + 26)));
    }

    [Fact]
    public void Short_name_generation_avoids_collisions()
    {
        var b = new FatImageBuilder(timestamp: T);
        for (int i = 0; i < 12; i++) b.AddFile($"longfilename{i}.module", [(byte)i]);
        b.AddFile("LONGFI~1.MOD", [99]); // a real 8.3 name that the generator must not reuse
        var r = new FatReader(b.Build(32 << 20));
        for (int i = 0; i < 12; i++) Assert.Equal(new[] { (byte)i }, r.TryReadFile($"longfilename{i}.module"));
        Assert.Equal(new byte[] { 99 }, r.TryReadFile("LONGFI~1.MOD"));
    }

    [Fact]
    public void Lfn_checksum_matches_spec_example()
    {
        // Checksum is defined over the 11-byte short name
        var sn = Encoding.ASCII.GetBytes("BOOTX64 EFI");
        byte sum = 0;
        foreach (var c in sn) sum = (byte)(((sum & 1) << 7) + (sum >> 1) + c);
        Assert.Equal(sum, FatImageBuilder.Checksum(sn));
    }

    [Fact]
    public void Overfull_image_is_rejected() =>
        Assert.Throws<InvalidOperationException>(() => new FatImageBuilder().AddFile("BIG.BIN", new byte[40 << 20]).Build(32 << 20));

    [Fact]
    public void Duplicate_and_invalid_names_are_rejected()
    {
        Assert.Throws<InvalidOperationException>(() => new FatImageBuilder().AddFile("a.txt", []).AddFile("A.TXT", []));
        Assert.Throws<ArgumentException>(() => new FatImageBuilder().AddFile("bad?.txt", []));
        Assert.Throws<ArgumentException>(() => new FatImageBuilder().AddFile("../x", []));
    }
}

public class BiosBootInstallerTests
{
    private static byte[] FakeBootImg()
    {
        var b = new byte[512];
        for (int i = 0; i < 440; i++) b[i] = 0xB0;
        b[0x66] = 0xEB; b[0x67] = 0x05; // drive-check jmp
        b[510] = 0x55; b[511] = 0xAA;
        return b;
    }

    private static byte[] FakeCoreImg(int sectors)
    {
        var c = new byte[sectors * 512 - 100]; // not a sector multiple, like real core.img
        BinaryPrimitives.WriteUInt16LittleEndian(c.AsSpan(510), 0x820); // diskboot blocklist segment
        c[0] = 0x52;
        return c;
    }

    private static byte[] ExistingMbr()
    {
        var m = new byte[512];
        BinaryPrimitives.WriteUInt32LittleEndian(m.AsSpan(0x1B8), 0xCAFEBABE); // disk signature
        m[446] = 0x80; m[446 + 4] = 0xEF;                                      // a partition entry
        m[510] = 0x55; m[511] = 0xAA;
        return m;
    }

    [Fact]
    public void Patches_boot_img_and_core_blocklist()
    {
        var r = BiosBootInstaller.Prepare(FakeBootImg(), FakeCoreImg(60), ExistingMbr(), 1 << 20);

        Assert.Equal(1UL, BinaryPrimitives.ReadUInt64LittleEndian(r.Mbr.AsSpan(0x5C)));   // kernel sector
        Assert.Equal(0x90, r.Mbr[0x66]); Assert.Equal(0x90, r.Mbr[0x67]);                 // drive check NOP'd
        Assert.Equal(0xCAFEBABEu, BinaryPrimitives.ReadUInt32LittleEndian(r.Mbr.AsSpan(0x1B8))); // signature kept
        Assert.Equal(0xEF, r.Mbr[446 + 4]);                                                // partition table kept
        Assert.Equal(0x55, r.Mbr[510]);

        Assert.Equal(60 * 512, r.CoreImage.Length);                                       // padded to sectors
        Assert.Equal(2UL, BinaryPrimitives.ReadUInt64LittleEndian(r.CoreImage.AsSpan(500)));  // rest starts at sector 2
        Assert.Equal(59, BinaryPrimitives.ReadUInt16LittleEndian(r.CoreImage.AsSpan(508)));   // 59 more sectors
        Assert.Equal(0x820, BinaryPrimitives.ReadUInt16LittleEndian(r.CoreImage.AsSpan(510))); // segment untouched
        Assert.Equal(1, r.CoreStartSector);
    }

    [Fact]
    public void Core_too_big_for_gap_is_rejected() =>
        Assert.Throws<InvalidOperationException>(() => BiosBootInstaller.Prepare(FakeBootImg(), FakeCoreImg(2100), ExistingMbr(), 1 << 20));

    [Fact]
    public void Non_grub_core_is_rejected() =>
        Assert.Throws<InvalidDataException>(() => BiosBootInstaller.Prepare(FakeBootImg(), new byte[4096], ExistingMbr(), 1 << 20));
}

public class BundleAndEspTests
{
    private static string MakeBundleDir(bool bios = true)
    {
        string d = Path.Combine(Path.GetTempPath(), "mbbundle_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(d, "esp", "EFI", "BOOT"));
        File.WriteAllBytes(Path.Combine(d, "esp", "EFI", "BOOT", "BOOTX64.EFI"), [0x4D, 0x5A, 1, 2]);
        File.WriteAllBytes(Path.Combine(d, "esp", "wimboot"), [7, 7]);
        File.WriteAllText(Path.Combine(d, "VERSION"), "1.2.3 grub-2.12\n");
        if (bios)
        {
            Directory.CreateDirectory(Path.Combine(d, "bios"));
            var boot = new byte[512]; boot[510] = 0x55; boot[511] = 0xAA;
            File.WriteAllBytes(Path.Combine(d, "bios", "boot.img"), boot);
            File.WriteAllBytes(Path.Combine(d, "bios", "core.img"), new byte[1024]);
        }
        return d;
    }

    [Fact]
    public void Loads_bundle_and_reports_capabilities()
    {
        var dir = MakeBundleDir();
        try
        {
            var b = BootBundle.Load(dir);
            Assert.Equal("1.2.3 grub-2.12", b.Version);
            Assert.True(b.SupportsUefiX64);
            Assert.False(b.SupportsUefiArm64);
            Assert.True(b.SupportsBios);
            Assert.True(b.HasWimboot);
            Assert.Contains("UEFI x64", b.Describe());
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Rejects_bad_boot_img()
    {
        var dir = MakeBundleDir();
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "bios", "boot.img"), new byte[100]);
            Assert.Throws<InvalidDataException>(() => BootBundle.Load(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Missing_bundle_folder_gives_helpful_error() =>
        Assert.Contains("build-bootfiles", Assert.Throws<DirectoryNotFoundException>(() => BootBundle.Load(@"Z:\does\not\exist")).Message);

    [Fact]
    public void Esp_image_contains_bundle_cfg_and_stamp()
    {
        var dir = MakeBundleDir(bios: false);
        try
        {
            var b = BootBundle.Load(dir);
            var when = new DateTime(2026, 11, 27, 12, 0, 0);
            var img = EspImageFactory.Build(b, 32 << 20, 62_500_000, "Gpt", "set timeout=1\n", when);
            Assert.Equal(32 << 20, img.Length);
            var r = new FatReader(img);
            Assert.Equal(new byte[] { 0x4D, 0x5A, 1, 2 }, r.TryReadFile("EFI/BOOT/BOOTX64.EFI"));
            Assert.Equal(new byte[] { 7, 7 }, r.TryReadFile("wimboot"));
            Assert.Equal("set timeout=1\n", Encoding.UTF8.GetString(r.TryReadFile("grub/grub.cfg")!));
            var stamp = BootloaderStamp.Parse(r.TryReadFile(BootloaderStamp.FileName));
            Assert.NotNull(stamp);
            Assert.Equal("1.2.3 grub-2.12", stamp!.BundleVersion);
            Assert.Equal("Gpt", stamp.Scheme);
            Assert.Equal(when, stamp.Installed);
            Assert.Equal(62_500_000u, BinaryPrimitives.ReadUInt32LittleEndian(img.AsSpan(28)));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Stamp_parse_rejects_garbage()
    {
        Assert.Null(BootloaderStamp.Parse(null));
        Assert.Null(BootloaderStamp.Parse(Encoding.ASCII.GetBytes("hello")));
    }
}

public class LayoutDetectionTests
{
    [Theory]
    [InlineData(TargetScheme.Gpt)]
    [InlineData(TargetScheme.Mbr)]
    public void Our_own_layout_round_trips_and_is_recognized(TargetScheme scheme)
    {
        var plan = LayoutPlanner.Plan(32_015_679_488, 512, scheme, DataFileSystem.ExFat, 64);
        var bytes = DriveLayoutSerializer.BuildDriveLayout(plan, 0x11223344, Guid.NewGuid());
        var (style, parts) = DriveLayoutSerializer.ParseDriveLayout(bytes);

        Assert.Equal(scheme == TargetScheme.Gpt ? PartitionStyle.Gpt : PartitionStyle.Mbr, style);
        Assert.Equal(2, parts.Count);                     // empty MBR slots skipped
        Assert.Equal(plan.Boot.StartOffset, parts[1].StartOffset);

        var m = UsbBuilder.MatchLayout(style, parts);
        Assert.NotNull(m);
        Assert.Equal(scheme, m!.Value.Scheme);
        Assert.Equal(64L << 20, m.Value.Esp.Length);
    }

    [Fact]
    public void Foreign_layouts_are_not_recognized()
    {
        var p = new DriveLayoutSerializer.ExistingPartition(1, 1 << 20, 30_000_000_000, PartitionStyle.Mbr, 0x0C, true, Guid.Empty);
        Assert.Null(UsbBuilder.MatchLayout(PartitionStyle.Mbr, [p]));                           // single FAT32 partition
        var esp = new DriveLayoutSerializer.ExistingPartition(2, 30_001_000_000, 32 << 20, PartitionStyle.Mbr, 0x07, false, Guid.Empty);
        Assert.Null(UsbBuilder.MatchLayout(PartitionStyle.Mbr, [p, esp]));                      // 2nd partition not 0xEF
        var bigEsp = esp with { MbrType = 0xEF, Length = 500L << 20 };
        Assert.Null(UsbBuilder.MatchLayout(PartitionStyle.Mbr, [p, bigEsp]));                   // ESP too large to be ours
    }

    [Fact]
    public void Parses_extents_with_offsets()
    {
        var b = new byte[8 + 24];
        BinaryPrimitives.WriteInt32LittleEndian(b, 1);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), 4);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(16), 1 << 20);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(24), 999_000_000);
        var e = Assert.Single(DiskEnumerator.ParseExtents(b));
        Assert.Equal(new DiskExtent(4, 1 << 20, 999_000_000), e);
    }
}

public class DynamicGrubConfigTests
{
    [Fact]
    public void Scans_each_folder_and_root_at_boot()
    {
        var cfg = GrubConfigGenerator.GenerateDynamic(new GrubMenuOptions { DataVolumeLabel = "MULTIBOOT", TimeoutSeconds = 7 });
        Assert.Contains("search --no-floppy --set=isopart --label MULTIBOOT", cfg);
        // No default chosen → never auto-boot (the default would be a submenu, which GRUB cannot boot)
        Assert.Contains("set timeout=-1", cfg);
        Assert.Contains("set timeout=7", GrubConfigGenerator.GenerateDynamic(new GrubMenuOptions { TimeoutSeconds = 7, DefaultEntry = 2 }));
        foreach (var f in GrubConfigGenerator.DefaultScanFolders)
            Assert.Contains($"submenu \"{f}\" {{ mb_scan /{f} }}", cfg);
        Assert.Contains("mb_scan \"\"", cfg);
        Assert.Contains("for iso in ($isopart)$1/*.iso", cfg);
        Assert.Contains("menuentry \"$title\" \"$rel\" { mb_boot \"$2\" }", cfg);
    }

    [Fact]
    public void Probes_every_supported_family()
    {
        var cfg = GrubConfigGenerator.GenerateDynamic();
        Assert.Contains("[ -f (loop)/sources/boot.wim ]", cfg);
        Assert.Contains("boot=casper iso-scan/filename=$isofile", cfg);
        Assert.Contains("findiso=$isofile", cfg);
        Assert.Contains("img_dev=/dev/disk/by-label/MULTIBOOT img_loop=$isofile", cfg);
        Assert.Contains("root=live:CDLABEL=$isolabel", cfg);
        Assert.Contains("persistent-path=/persistence/$isoname/", cfg);
        Assert.DoesNotContain("{{", cfg);  // no un-interpolated raw-string holes
        // Found in QEMU: "loopback -d loop" errors "device not found" on the first boot attempt
        Assert.DoesNotContain("loopback -d", cfg);
        Assert.DoesNotContain("\r", cfg);
    }

    [Fact]
    public void Braces_are_balanced()
    {
        var cfg = GrubConfigGenerator.GenerateDynamic();
        Assert.Equal(cfg.Count(c => c == '{'), cfg.Count(c => c == '}'));
    }

    [Fact]
    public void SystemRescue_and_generic_fallback_are_emitted()
    {
        var cfg = GrubConfigGenerator.GenerateDynamic();
        // SystemRescue (password reset: chntpw + Linux chroot) — archiso, same img_dev+img_loop pattern as Arch.
        // The QEMU boot test proved its kernel/initramfs load and mount the data partition; archisolabel alone
        // left airootfs.sfs unfound, so img_dev (by-label) + img_loop is used, matching SystemRescue's loopback.cfg.
        Assert.Contains("[ -d (loop)/sysresccd ]", cfg);
        Assert.Contains("archisobasedir=sysresccd img_dev=/dev/disk/by-label/MULTIBOOT img_loop=$isofile", cfg);
        // Other rescue ISOs that ship their own loopback.cfg (Kaspersky, Debian, Kali, …)
        Assert.Contains("[ -f (loop)/boot/grub/loopback.cfg ]", cfg);
        Assert.Contains("configfile (loop)/boot/grub/loopback.cfg", cfg);
        // Generic UEFI fallback: chainload the ISO's own EFI boot manager
        Assert.Contains("chainloader (loop)/efi/boot/bootx64.efi", cfg);
        Assert.Contains("chainloader (loop)/efi/boot/bootia32.efi", cfg);
        // Generic BIOS fallback: Syslinux memdisk
        Assert.Contains("linux16 ($root)/memdisk iso raw", cfg);
        Assert.Contains("initrd16 ($isopart)$isofile", cfg);
    }

    [Fact]
    public void Rejects_unsafe_folder_names() =>
        Assert.Throws<ArgumentException>(() => GrubConfigGenerator.GenerateDynamic(folders: ["ok", "bad folder"]));
}
