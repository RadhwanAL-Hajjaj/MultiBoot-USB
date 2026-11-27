namespace MultiBoot.Core.Disk;

/// <summary>STORAGE_BUS_TYPE from winioctl.h.</summary>
public enum StorageBusType
{
    Unknown = 0x00, Scsi = 0x01, Atapi = 0x02, Ata = 0x03, Ieee1394 = 0x04, Ssa = 0x05,
    Fibre = 0x06, Usb = 0x07, Raid = 0x08, iScsi = 0x09, Sas = 0x0A, Sata = 0x0B,
    Sd = 0x0C, Mmc = 0x0D, Virtual = 0x0E, FileBackedVirtual = 0x0F, Spaces = 0x10,
    Nvme = 0x11, Scm = 0x12, Ufs = 0x13,
}

public enum PartitionStyle { Mbr = 0, Gpt = 1, Raw = 2, Unknown = -1 }

public sealed record DiskInfo
{
    public required int Number { get; init; }
    public string DevicePath => $@"\\.\PhysicalDrive{Number}";
    public required StorageBusType BusType { get; init; }
    public required bool RemovableMedia { get; init; }
    public string Vendor { get; init; } = "";
    public string Product { get; init; } = "";
    public string Revision { get; init; } = "";
    public string Serial { get; init; } = "";
    public long SizeBytes { get; init; }
    public int BytesPerSector { get; init; } = 512;
    public PartitionStyle PartitionStyle { get; init; } = PartitionStyle.Unknown;
    public int PartitionCount { get; init; }
    /// <summary>Drive letters (e.g. "E:\") of volumes that live on this disk.</summary>
    public IReadOnlyList<string> MountPoints { get; init; } = [];

    /// <summary>Stable-enough identity used to detect the user swapping sticks between selection and write.</summary>
    public string Fingerprint => $"{Number}|{BusType}|{Vendor}|{Product}|{Serial}|{SizeBytes}";

    public string DisplayName
    {
        get
        {
            string name = $"{Vendor} {Product}".Trim();
            if (name.Length == 0) name = "Unknown device";
            string letters = MountPoints.Count > 0 ? $" [{string.Join(" ", MountPoints.Select(m => m.TrimEnd('\\')))}]" : "";
            return $"Disk {Number}: {name} — {FormatSize(SizeBytes)} — {PartitionStyle}{letters}";
        }
    }

    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes; int u = 0;
        while (v >= 1000 && u < units.Length - 1) { v /= 1000; u++; }
        return $"{v:0.#} {units[u]}";
    }
}
