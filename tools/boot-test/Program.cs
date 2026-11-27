using System.Buffers.Binary;
using MultiBoot.Core.Boot;
using MultiBoot.Core.Disk;
using MultiBoot.Core.Fat;
using EspCheck;

string outDir = args[0];
var bundle = BootBundle.Load(args.Length > 1 ? args[1] : Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "bootfiles"));
string dyn = GrubConfigGenerator.GenerateDynamic(new GrubMenuOptions { TimeoutSeconds = -1 });

foreach (var scheme in new[] { TargetScheme.Mbr, TargetScheme.Gpt })
{
    long size = 1L << 30;
    var plan = LayoutPlanner.Plan(size, 512, scheme, DataFileSystem.ExFat, 32);
    byte[] sector0 = new byte[512];
    byte[]? gpt = null, gptBackup = null;
    if (scheme == TargetScheme.Mbr)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(sector0.AsSpan(0x1B8), 0xA1B2C3D4);
        int i = 0;
        foreach (var p in plan.Partitions) MbrEntry(sector0, i++, p.MbrActive, p.MbrType, p.StartOffset / 512, p.Length / 512);
    }
    else
    {
        MbrEntry(sector0, 0, false, 0xEE, 1, Math.Min(size / 512 - 1, 0xFFFFFFFF)); // protective MBR
        (gpt, gptBackup) = BuildGpt(plan, size);
    }
    sector0[510] = 0x55; sector0[511] = 0xAA;

    // Data partition: a small FAT16 volume labelled MULTIBOOT holding fake ISOs (only the first 120 MiB is formatted).
    var data = new FatImageBuilder("MULTIBOOT")
        .AddFile("Linux/ubuntu-test.iso", new FakeIso { VolumeId = "Ubuntu 24.04 amd64" }.With("CASPER/VMLINUZ", "EFI/BOOT/BOOTX64.EFI").Build().ToArray())
        .AddFile("Linux/fedora-test.iso", new FakeIso { VolumeId = "Fedora-WS-Live-41" }.With("LIVEOS/", "IMAGES/PXEBOOT/VMLINUZ").Build().ToArray())
        .AddFile("Windows/win-test.iso", new FakeIso { VolumeId = "CCCOMA_X64FRE" }.With("SOURCES/BOOT.WIM", "BOOTMGR").Build().ToArray())
        .AddDirectory("Utilities").AddDirectory("Antivirus")
        .Build(120L << 20);

    var esp = EspImageFactory.Build(bundle, plan.Boot.Length, (uint)(plan.Boot.StartOffset / 512), scheme.ToString(), dyn);
    string path = Path.Combine(outDir, $"qemu-{scheme.ToString().ToLower()}.img");
    using var fs = new FileStream(path, FileMode.Create);
    fs.SetLength(size);
    if (scheme == TargetScheme.Mbr)
    {
        var bios = BiosBootInstaller.Prepare(bundle.BiosBootImg!, bundle.BiosCoreImg!, sector0, plan.Data.StartOffset);
        fs.Position = 0; fs.Write(bios.Mbr);
        fs.Position = 512; fs.Write(bios.CoreImage);
    }
    else
    {
        fs.Position = 0; fs.Write(sector0);
        fs.Position = 512; fs.Write(gpt!);
        fs.Position = size - gptBackup!.Length; fs.Write(gptBackup);
    }
    fs.Position = plan.Data.StartOffset; fs.Write(data);
    fs.Position = plan.Boot.StartOffset; fs.Write(esp);
    Console.WriteLine($"{path}: data@{plan.Data.StartOffset} esp@{plan.Boot.StartOffset}");
}

static void MbrEntry(byte[] s, int i, bool active, byte type, long lba, long count)
{
    int e = 446 + 16 * i;
    s[e] = (byte)(active ? 0x80 : 0);
    s[e + 1] = 0xFE; s[e + 2] = 0xFF; s[e + 3] = 0xFF; s[e + 4] = type; s[e + 5] = 0xFE; s[e + 6] = 0xFF; s[e + 7] = 0xFF;
    BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(e + 8), (uint)lba);
    BinaryPrimitives.WriteUInt32LittleEndian(s.AsSpan(e + 12), (uint)count);
}

// Minimal GPT (what IOCTL_DISK_CREATE_DISK + SET_DRIVE_LAYOUT_EX would leave on disk) for QEMU testing.
static (byte[] Primary, byte[] Backup) BuildGpt(LayoutPlan plan, long size)
{
    long lastLba = size / 512 - 1;
    var entries = new byte[128 * 128];
    int idx = 0;
    foreach (var p in plan.Partitions)
    {
        var e = entries.AsSpan(idx++ * 128, 128);
        p.GptType.TryWriteBytes(e);
        Guid.NewGuid().TryWriteBytes(e[16..]);
        BinaryPrimitives.WriteInt64LittleEndian(e[32..], p.StartOffset / 512);
        BinaryPrimitives.WriteInt64LittleEndian(e[40..], (p.StartOffset + p.Length) / 512 - 1);
        BinaryPrimitives.WriteUInt64LittleEndian(e[48..], p.GptAttributes);
        System.Text.Encoding.Unicode.GetBytes(p.GptName).CopyTo(e[56..]);
    }
    uint entCrc = Crc32(entries);
    var diskId = Guid.NewGuid();
    byte[] Header(long my, long alt, long entriesLba)
    {
        var h = new byte[512];
        System.Text.Encoding.ASCII.GetBytes("EFI PART").CopyTo(h, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(8), 0x00010000);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(12), 92);
        BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(24), my);
        BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(32), alt);
        BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(40), 34);
        BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(48), lastLba - 33);
        diskId.TryWriteBytes(h.AsSpan(56));
        BinaryPrimitives.WriteInt64LittleEndian(h.AsSpan(72), entriesLba);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(80), 128);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(84), 128);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(88), entCrc);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), Crc32(h.AsSpan(0, 92)));
        return h;
    }
    var primary = Header(1, lastLba, 2).Concat(entries).ToArray();
    var backup = entries.Concat(Header(lastLba, 1, lastLba - 32)).ToArray();
    return (primary, backup);
}

static uint Crc32(ReadOnlySpan<byte> data)
{
    uint crc = 0xFFFFFFFF;
    foreach (var b in data) { crc ^= b; for (int k = 0; k < 8; k++) crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1)); }
    return ~crc;
}

