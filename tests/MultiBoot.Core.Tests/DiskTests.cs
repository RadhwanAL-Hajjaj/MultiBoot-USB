using System.Buffers.Binary;
using System.Text;
using MultiBoot.Core.Disk;

namespace MultiBoot.Core.Tests;

public class DriveSafetyPolicyTests
{
    private static DiskInfo Disk(int n = 3, StorageBusType bus = StorageBusType.Usb, long size = 32_000_000_000) =>
        new() { Number = n, BusType = bus, RemovableMedia = true, SizeBytes = size };

    private static readonly IReadOnlySet<int> SystemIs0 = new HashSet<int> { 0 };

    [Theory]
    [InlineData(StorageBusType.Sata)]
    [InlineData(StorageBusType.Nvme)]
    [InlineData(StorageBusType.Ata)]
    [InlineData(StorageBusType.Raid)]
    [InlineData(StorageBusType.Scsi)]
    [InlineData(StorageBusType.Sas)]
    [InlineData(StorageBusType.Virtual)]
    [InlineData(StorageBusType.FileBackedVirtual)]
    [InlineData(StorageBusType.Spaces)]
    [InlineData(StorageBusType.Unknown)]
    public void Non_usb_buses_are_blocked(StorageBusType bus) =>
        Assert.False(DriveSafetyPolicy.Evaluate(Disk(bus: bus), SystemIs0).Allowed);

    [Fact]
    public void Usb_stick_is_allowed() => Assert.True(DriveSafetyPolicy.Evaluate(Disk(), SystemIs0).Allowed);

    [Fact]
    public void Protected_disk_is_blocked_even_if_usb()
    {
        // e.g. Windows To Go, or running this app from the stick itself
        var v = DriveSafetyPolicy.Evaluate(Disk(n: 0), SystemIs0);
        Assert.False(v.Allowed);
        Assert.Contains("Windows", v.Reason);
    }

    [Fact]
    public void Vhd_is_blocked_unless_test_flag_given()
    {
        var vhd = Disk(bus: StorageBusType.FileBackedVirtual);
        Assert.False(DriveSafetyPolicy.Evaluate(vhd, SystemIs0).Allowed);
        Assert.True(DriveSafetyPolicy.Evaluate(vhd, SystemIs0, allowVhdForTesting: true).Allowed);
    }

    [Theory]
    [InlineData(StorageBusType.Sata)]
    [InlineData(StorageBusType.Nvme)]
    [InlineData(StorageBusType.Virtual)]
    [InlineData(StorageBusType.Spaces)]
    public void Test_flag_never_admits_other_buses(StorageBusType bus) =>
        Assert.False(DriveSafetyPolicy.Evaluate(Disk(bus: bus), SystemIs0, allowVhdForTesting: true).Allowed);

    [Fact]
    public void Test_flag_never_admits_protected_disk() =>
        Assert.False(DriveSafetyPolicy.Evaluate(Disk(n: 0, bus: StorageBusType.FileBackedVirtual), SystemIs0, allowVhdForTesting: true).Allowed);

    [Fact]
    public void Empty_card_reader_is_blocked() => Assert.False(DriveSafetyPolicy.Evaluate(Disk(size: 0), SystemIs0).Allowed);

    [Fact]
    public void Tiny_device_is_blocked() => Assert.False(DriveSafetyPolicy.Evaluate(Disk(size: 512L << 20), SystemIs0).Allowed);
}

public class VolumeFormatterPathTests
{
    [Theory]
    [InlineData(@"\\?\Volume{dd8ce855-0000-0000-0000-100000000000}\", @"\\?\Volume{dd8ce855-0000-0000-0000-100000000000}")]
    [InlineData(@"\\?\Volume{dd8ce855-0000-0000-0000-100000000000}", @"\\?\Volume{dd8ce855-0000-0000-0000-100000000000}")]
    [InlineData(@"E:\", @"E:\")]
    [InlineData(@"E:", @"E:\")]
    public void Volume_guid_paths_lose_trailing_backslash(string input, string expected) =>
        Assert.Equal(expected, VolumeFormatter.NormalizeForFormatEx(input));
}

public class WipeRangeTests
{
    [Theory]
    [InlineData(61_530_439_680L, 512)]   // the real SanDisk stick
    [InlineData(4_831_838_208L, 512)]
    [InlineData(32_015_679_488L, 4096)]
    public void Wipes_first_and_last_mib_sector_aligned(long size, int sector)
    {
        var r = DiskPartitioner.WipeRanges(size, sector);
        Assert.Equal(2, r.Length);
        Assert.Equal((0L, 1 << 20), r[0]);
        Assert.Equal(0, r[1].Offset % sector);
        Assert.Equal(size, r[1].Offset + r[1].Length);          // reaches the very end (backup GPT lives there)
        Assert.InRange(r[1].Length, 1 << 20, (1 << 20) + sector);
    }

    [Fact]
    public void Tiny_disk_gets_one_range() => Assert.Single(DiskPartitioner.WipeRanges(1_500_000, 512));
}

public class LayoutPlannerTests
{
    private const long GB32 = 32_015_679_488; // a real 32 GB stick

    [Theory]
    [InlineData(TargetScheme.Gpt, 512)]
    [InlineData(TargetScheme.Gpt, 4096)]
    [InlineData(TargetScheme.Mbr, 512)]
    public void Layout_is_aligned_non_overlapping_and_in_bounds(TargetScheme scheme, int sector)
    {
        var plan = LayoutPlanner.Plan(GB32, sector, scheme, DataFileSystem.ExFat, 32);
        var d = plan.Data; var esp = plan.Boot;

        Assert.Equal(1L << 20, d.StartOffset);
        Assert.Equal(0, esp.StartOffset % LayoutPlanner.Alignment);
        Assert.Equal(d.EndOffset, esp.StartOffset);          // data runs right up to the ESP
        Assert.Equal(32L << 20, esp.Length);
        Assert.Equal(0, d.Length % sector);
        long limit = scheme == TargetScheme.Gpt ? GB32 - (128 * 128 + sector) : GB32;
        Assert.True(esp.EndOffset <= limit, "ESP overlaps backup GPT / end of disk");
        Assert.True(d.Length > GB32 - (40L << 20));
    }

    [Fact]
    public void Gpt_partition_types_and_attributes()
    {
        var plan = LayoutPlanner.Plan(GB32, 512, TargetScheme.Gpt, DataFileSystem.Ntfs);
        Assert.Equal(LayoutPlanner.GptBasicData, plan.Data.GptType);
        Assert.Equal(LayoutPlanner.GptEsp, plan.Boot.GptType);
        Assert.NotEqual(0UL, plan.Boot.GptAttributes & LayoutPlanner.GptAttrNoDriveLetter);
    }

    [Fact]
    public void Mbr_esp_is_type_EF_and_active()
    {
        var plan = LayoutPlanner.Plan(GB32, 512, TargetScheme.Mbr, DataFileSystem.ExFat);
        Assert.Equal(0xEF, plan.Boot.MbrType);
        Assert.True(plan.Boot.MbrActive);
        Assert.Equal(0x07, plan.Data.MbrType);
        Assert.False(plan.Data.MbrActive);
    }

    [Fact]
    public void Mbr_rejects_disks_over_2TiB_with_512_sectors() =>
        Assert.Throws<InvalidOperationException>(() => LayoutPlanner.Plan(3_000_000_000_000, 512, TargetScheme.Mbr, DataFileSystem.ExFat));

    [Fact]
    public void Esp_size_is_bounded()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => LayoutPlanner.Plan(GB32, 512, TargetScheme.Gpt, DataFileSystem.ExFat, 16));
        Assert.Throws<ArgumentOutOfRangeException>(() => LayoutPlanner.Plan(GB32, 512, TargetScheme.Gpt, DataFileSystem.ExFat, 128));
    }
}

public class DriveLayoutSerializerTests
{
    private static readonly Guid DiskId = new("11111111-2222-3333-4444-555555555555");

    [Fact]
    public void Gpt_layout_matches_win32_struct_offsets()
    {
        var plan = LayoutPlanner.Plan(32_015_679_488, 512, TargetScheme.Gpt, DataFileSystem.ExFat);
        int idSeq = 0;
        var b = DriveLayoutSerializer.BuildDriveLayout(plan, 0, DiskId, () => new Guid(++idSeq, 0, 0, new byte[8]));

        Assert.Equal(48 + 2 * 144, b.Length);
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(b));       // PARTITION_STYLE_GPT
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(4)));
        Assert.Equal(DiskId, new Guid(b.AsSpan(8, 16)));
        Assert.Equal(128, BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(40)));

        int e1 = 48 + 144; // ESP entry
        Assert.Equal(plan.Boot.StartOffset, BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(e1 + 8)));
        Assert.Equal(plan.Boot.Length, BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(e1 + 16)));
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(e1 + 24)));
        Assert.Equal(1, b[e1 + 28]);                                        // RewritePartition
        Assert.Equal(LayoutPlanner.GptEsp, new Guid(b.AsSpan(e1 + 32, 16)));
        Assert.Equal(new Guid(2, 0, 0, new byte[8]), new Guid(b.AsSpan(e1 + 48, 16)));
        Assert.Equal(plan.Boot.GptAttributes, BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(e1 + 64)));
        Assert.Equal("MBOOT-EFI", Encoding.Unicode.GetString(b, e1 + 72, 18));
    }

    [Fact]
    public void Mbr_layout_has_four_slots_and_correct_union()
    {
        var plan = LayoutPlanner.Plan(32_015_679_488, 512, TargetScheme.Mbr, DataFileSystem.ExFat);
        var b = DriveLayoutSerializer.BuildDriveLayout(plan, 0xDEADBEEF, Guid.Empty);

        Assert.Equal(48 + 4 * 144, b.Length);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(b));
        Assert.Equal(4, BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(4)));
        Assert.Equal(0xDEADBEEF, BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(8)));

        int e0 = 48, e1 = 48 + 144, e2 = 48 + 288;
        Assert.Equal(0x07, b[e0 + 32]);
        Assert.Equal(0, b[e0 + 33]);
        Assert.Equal((uint)(plan.Data.StartOffset / 512), BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(e0 + 36)));
        Assert.Equal(0xEF, b[e1 + 32]);
        Assert.Equal(1, b[e1 + 33]);                                        // BootIndicator
        Assert.Equal(0, BinaryPrimitives.ReadInt64LittleEndian(b.AsSpan(e2 + 16))); // empty slot
        Assert.Equal(1, b[e2 + 28]);                                        // ...but rewritten (cleared)
    }

    [Fact]
    public void CreateDisk_layouts()
    {
        var g = DriveLayoutSerializer.BuildCreateDisk(TargetScheme.Gpt, 0, DiskId);
        Assert.Equal(24, g.Length);
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(g));
        Assert.Equal(DiskId, new Guid(g.AsSpan(4, 16)));
        Assert.Equal(128, BinaryPrimitives.ReadInt32LittleEndian(g.AsSpan(20)));

        var m = DriveLayoutSerializer.BuildCreateDisk(TargetScheme.Mbr, 0x12345678, Guid.Empty);
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(m));
        Assert.Equal(0x12345678u, BinaryPrimitives.ReadUInt32LittleEndian(m.AsSpan(4)));
    }
}

public class DescriptorParsingTests
{
    [Fact]
    public void Parses_storage_device_descriptor()
    {
        var b = new byte[128];
        b[10] = 1; // removable
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(12), 40);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(16), 50);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(20), 70);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(24), 0);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(28), (int)StorageBusType.Usb);
        Encoding.ASCII.GetBytes("SanDisk ").CopyTo(b, 40);
        Encoding.ASCII.GetBytes("Ultra USB 3.0   ").CopyTo(b, 50);
        Encoding.ASCII.GetBytes("1.00").CopyTo(b, 70);

        var d = DiskEnumerator.ParseDeviceDescriptor(b);
        Assert.Equal(StorageBusType.Usb, d.BusType);
        Assert.True(d.Removable);
        Assert.Equal("SanDisk", d.Vendor);
        Assert.Equal("Ultra USB 3.0", d.Product);
        Assert.Equal("1.00", d.Revision);
        Assert.Equal("", d.Serial);
    }

    [Fact]
    public void Parses_disk_extents_and_dedupes()
    {
        var b = new byte[8 + 3 * 24];
        BinaryPrimitives.WriteInt32LittleEndian(b, 3);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(8), 2);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(32), 2);
        BinaryPrimitives.WriteInt32LittleEndian(b.AsSpan(56), 5);
        Assert.Equal([2, 5], DiskEnumerator.ParseDiskExtents(b));
    }
}
