using System.Buffers.Binary;

namespace MultiBoot.Core.Boot;

/// <summary>
/// Reproduces what grub-setup does for an MBR disk with an embedding gap: patches GRUB's boot.img into the
/// MBR boot-code area and core.img into sectors 1..N (before the first partition at 1 MiB).
/// Pure byte manipulation — the caller writes the results to the disk.
/// </summary>
public static class BiosBootInstaller
{
    public const int SectorSize = 512;
    public const int MbrCodeLength = 0x1B8;            // 440 bytes; disk signature + partition table follow
    private const int BpbStart = 0x03, BpbEnd = 0x5A;  // GRUB_BOOT_MACHINE_BPB_START/END
    private const int KernelSectorOffset = 0x5C;       // GRUB_BOOT_MACHINE_KERNEL_SECTOR (u64)
    private const int DriveCheckOffset = 0x66;         // GRUB_BOOT_MACHINE_DRIVE_CHECK (u16)
    private const int BlocklistSize = 12;              // struct grub_boot_blocklist { u64 start; u16 len; u16 segment; }
    public const long EmbedStartSector = 1;

    public sealed record Result(byte[] Mbr, byte[] CoreImage, long CoreStartSector);

    /// <param name="existingMbr">The current sector 0 (with the partition table we just wrote).</param>
    /// <param name="firstPartitionOffset">Byte offset of the first partition — the gap ends there.</param>
    public static Result Prepare(byte[] bootImg, byte[] coreImg, byte[] existingMbr, long firstPartitionOffset)
    {
        if (bootImg.Length != SectorSize) throw new ArgumentException("boot.img must be 512 bytes");
        if (existingMbr.Length != SectorSize) throw new ArgumentException("MBR must be 512 bytes");
        if (coreImg.Length < SectorSize) throw new ArgumentException("core.img too small");

        long gapSectors = firstPartitionOffset / SectorSize - EmbedStartSector;
        int coreSectors = (coreImg.Length + SectorSize - 1) / SectorSize;
        if (coreSectors > gapSectors)
            throw new InvalidOperationException($"core.img needs {coreSectors} sectors but the embedding gap has {gapSectors}");

        // --- core.img: point diskboot's blocklist at the rest of core.img ---
        var core = new byte[coreSectors * SectorSize];
        coreImg.CopyTo(core, 0);
        int bl = SectorSize - BlocklistSize;
        ushort segment = BinaryPrimitives.ReadUInt16LittleEndian(core.AsSpan(bl + 10));
        if (segment == 0) throw new InvalidDataException("core.img first sector does not look like GRUB diskboot.img (no blocklist segment)");
        BinaryPrimitives.WriteUInt64LittleEndian(core.AsSpan(bl), (ulong)(EmbedStartSector + 1));
        BinaryPrimitives.WriteUInt16LittleEndian(core.AsSpan(bl + 8), (ushort)(coreSectors - 1));

        // --- boot.img → MBR, keeping disk signature + partition table + 55AA ---
        var boot = (byte[])bootImg.Clone();
        Array.Copy(existingMbr, BpbStart, boot, BpbStart, BpbEnd - BpbStart);
        BinaryPrimitives.WriteUInt64LittleEndian(boot.AsSpan(KernelSectorOffset), (ulong)EmbedStartSector);
        boot[DriveCheckOffset] = 0x90; boot[DriveCheckOffset + 1] = 0x90; // hard-disk mode: trust BIOS drive number in DL

        var mbr = (byte[])existingMbr.Clone();
        Array.Copy(boot, 0, mbr, 0, MbrCodeLength);
        mbr[510] = 0x55; mbr[511] = 0xAA;
        return new Result(mbr, core, EmbedStartSector);
    }
}
