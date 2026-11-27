using System.Buffers.Binary;
using System.Text;

namespace MultiBoot.Core.Fat;

/// <summary>
/// Builds a complete FAT16 filesystem image in memory (boot sector, two FATs, root directory, data area)
/// with long-file-name support. Used for the hidden ESP: the whole partition is produced as one byte array
/// and written raw, so Windows never has to mount or format the ESP — and "Update bootloader only"
/// is just rewriting partition 2.
///
/// Follows the Microsoft "FAT: General Overview of On-Disk Format" spec (v1.03).
/// </summary>
public sealed class FatImageBuilder
{
    public const int BytesPerSector = 512;
    private const int SectorsPerCluster = 4;           // 2 KiB clusters
    private const int ClusterBytes = BytesPerSector * SectorsPerCluster;
    private const int RootEntries = 512;
    private const int ReservedSectors = 1;
    private const int NumFats = 2;
    private const int MinClusters = 4085, MaxClusters = 65524; // FAT16 range

    private readonly DirNode _root = new("", null);
    private readonly DateTime _timestamp;

    public string VolumeLabel { get; }
    public uint VolumeSerial { get; }
    /// <summary>LBA of the partition start on the disk (BPB_HiddSec).</summary>
    public uint HiddenSectors { get; init; }

    public FatImageBuilder(string volumeLabel = "MBOOT-EFI", uint? serial = null, DateTime? timestamp = null)
    {
        if (volumeLabel.Length > 11 || volumeLabel.Any(c => c > 0x7E || c < 0x20 || "\"*+,./:;<=>?[\\]|".Contains(c)))
            throw new ArgumentException("Invalid FAT volume label", nameof(volumeLabel));
        VolumeLabel = volumeLabel.ToUpperInvariant();
        VolumeSerial = serial ?? (uint)Random.Shared.Next();
        _timestamp = timestamp ?? DateTime.Now;
    }

    // ---------------- tree ----------------

    private abstract class Node(string name, DirNode? parent)
    {
        public string Name { get; } = name;
        public DirNode? Parent { get; } = parent;
        public int FirstCluster;
        public byte[] ShortName = new byte[11];
        public List<byte[]> LfnEntries = [];
    }

    private sealed class DirNode(string name, DirNode? parent) : Node(name, parent)
    {
        public readonly List<Node> Children = [];
        public int ClusterCount;
    }

    private sealed class FileNode(string name, DirNode parent, byte[] data) : Node(name, parent)
    {
        public byte[] Data { get; } = data;
    }

    /// <summary>Adds a file; intermediate directories are created. Path separator is '/' or '\'.</summary>
    public FatImageBuilder AddFile(string path, byte[] data)
    {
        var parts = Split(path);
        var dir = EnsureDir(parts[..^1]);
        var name = parts[^1];
        if (dir.Children.Any(c => c.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"Duplicate entry: {path}");
        dir.Children.Add(new FileNode(name, dir, data));
        return this;
    }

    public FatImageBuilder AddDirectory(string path)
    {
        EnsureDir(Split(path));
        return this;
    }

    private DirNode EnsureDir(string[] parts)
    {
        var cur = _root;
        foreach (var p in parts)
        {
            var existing = cur.Children.FirstOrDefault(c => c.Name.Equals(p, StringComparison.OrdinalIgnoreCase));
            if (existing is FileNode) throw new InvalidOperationException($"'{p}' is a file, not a directory");
            if (existing is DirNode d) { cur = d; continue; }
            var nd = new DirNode(p, cur);
            cur.Children.Add(nd);
            cur = nd;
        }
        return cur;
    }

    private static string[] Split(string path)
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) throw new ArgumentException("Empty path");
        foreach (var p in parts)
        {
            if (p is "." or ".." || p.Length > 255 || p.IndexOfAny(['"', '*', ':', '<', '>', '?', '|', '\0']) >= 0 || p.EndsWith('.') || p.EndsWith(' '))
                throw new ArgumentException($"Invalid FAT file name: '{p}'");
        }
        return parts;
    }

    // ---------------- geometry ----------------

    public readonly record struct Geometry(long TotalSectors, int FatSectors, int RootDirSectors, long DataStartSector, int ClusterCount);

    public static Geometry ComputeGeometry(long imageBytes)
    {
        if (imageBytes % BytesPerSector != 0) throw new ArgumentException("Image size must be a multiple of 512");
        long tot = imageBytes / BytesPerSector;
        int rootDirSectors = (RootEntries * 32 + BytesPerSector - 1) / BytesPerSector;
        long tmp1 = tot - (ReservedSectors + rootDirSectors);
        long tmp2 = 256L * SectorsPerCluster + NumFats;
        int fatSz = (int)((tmp1 + tmp2 - 1) / tmp2);
        long dataStart = ReservedSectors + (long)NumFats * fatSz + rootDirSectors;
        int clusters = (int)((tot - dataStart) / SectorsPerCluster);
        if (clusters is < MinClusters or > MaxClusters)
            throw new ArgumentOutOfRangeException(nameof(imageBytes), $"{imageBytes} bytes gives {clusters} clusters — outside FAT16 range");
        return new Geometry(tot, fatSz, rootDirSectors, dataStart, clusters);
    }

    // ---------------- build ----------------

    public byte[] Build(long imageBytes)
    {
        var g = ComputeGeometry(imageBytes);
        var img = new byte[imageBytes];

        AssignNames(_root);
        int nextCluster = 2;
        Allocate(_root, ref nextCluster);
        int usedClusters = nextCluster - 2;
        if (usedClusters > g.ClusterCount)
            throw new InvalidOperationException($"ESP content needs {usedClusters * (long)ClusterBytes:N0} bytes; partition holds {g.ClusterCount * (long)ClusterBytes:N0}");
        int rootEntryCount = _root.Children.Sum(c => 1 + c.LfnEntries.Count) + 1; // +1 volume label
        if (rootEntryCount > RootEntries) throw new InvalidOperationException("Too many entries in ESP root directory");

        WriteBootSector(img, g);

        // FAT
        var fat = new ushort[g.ClusterCount + 2];
        fat[0] = 0xFFF8; fat[1] = 0xFFFF;
        BuildChains(_root, fat);
        for (int f = 0; f < NumFats; f++)
        {
            int off = (ReservedSectors + f * g.FatSectors) * BytesPerSector;
            for (int i = 0; i < fat.Length; i++)
                BinaryPrimitives.WriteUInt16LittleEndian(img.AsSpan(off + i * 2), fat[i]);
        }

        // Root directory
        int rootOff = (ReservedSectors + NumFats * g.FatSectors) * BytesPerSector;
        var rootEntries = new List<byte[]> { MakeEntry(PadLabel(VolumeLabel), 0x08, 0, 0) };
        rootEntries.AddRange(EntriesFor(_root));
        for (int i = 0; i < rootEntries.Count; i++) rootEntries[i].CopyTo(img, rootOff + i * 32);

        WriteContents(_root, img, g);
        return img;
    }

    private void WriteBootSector(byte[] img, Geometry g)
    {
        var b = img.AsSpan(0, BytesPerSector);
        b[0] = 0xEB; b[1] = 0x3C; b[2] = 0x90;
        Encoding.ASCII.GetBytes("MSWIN4.1").CopyTo(b[3..]); // the spec-recommended OEM name for max compatibility
        BinaryPrimitives.WriteUInt16LittleEndian(b[11..], BytesPerSector);
        b[13] = SectorsPerCluster;
        BinaryPrimitives.WriteUInt16LittleEndian(b[14..], ReservedSectors);
        b[16] = NumFats;
        BinaryPrimitives.WriteUInt16LittleEndian(b[17..], RootEntries);
        if (g.TotalSectors < 0x10000) BinaryPrimitives.WriteUInt16LittleEndian(b[19..], (ushort)g.TotalSectors);
        b[21] = 0xF8;
        BinaryPrimitives.WriteUInt16LittleEndian(b[22..], (ushort)g.FatSectors);
        BinaryPrimitives.WriteUInt16LittleEndian(b[24..], 63);
        BinaryPrimitives.WriteUInt16LittleEndian(b[26..], 255);
        BinaryPrimitives.WriteUInt32LittleEndian(b[28..], HiddenSectors);
        if (g.TotalSectors >= 0x10000) BinaryPrimitives.WriteUInt32LittleEndian(b[32..], (uint)g.TotalSectors);
        b[36] = 0x80;
        b[38] = 0x29;
        BinaryPrimitives.WriteUInt32LittleEndian(b[39..], VolumeSerial);
        PadLabel(VolumeLabel).CopyTo(b[43..]);
        Encoding.ASCII.GetBytes("FAT16   ").CopyTo(b[54..]);
        // Boot code: print a message and halt if someone tries to boot this partition directly.
        byte[] msg = Encoding.ASCII.GetBytes("MultiBoot ESP - not a bootable partition.\r\n\0");
        // xor ax,ax; mov ds,ax; mov si,0x7C56; L: lodsb; test al,al; jz H; mov ah,0Eh; mov bx,7; int 10h; jmp L; H: hlt; jmp H
        byte[] code = [0x31, 0xC0, 0x8E, 0xD8, 0xBE, 0x56, 0x7C, 0xAC, 0x84, 0xC0, 0x74, 0x09, 0xB4, 0x0E, 0xBB, 0x07, 0x00, 0xCD, 0x10, 0xEB, 0xF2, 0xF4, 0xEB, 0xFD];
        code.CopyTo(b[62..]);
        msg.CopyTo(b[(62 + code.Length)..]); // 62 + 24 = 0x56
        b[510] = 0x55; b[511] = 0xAA;
    }

    private void AssignNames(DirNode dir)
    {
        var used = new HashSet<string>(StringComparer.Ordinal);
        // Pass 1: names that are already valid 8.3 claim their slot first, so generated ~N names can't collide.
        foreach (var c in dir.Children)
        {
            if (TryShortName(c.Name, out var sn))
            {
                c.ShortName = sn;
                c.LfnEntries = [];
                used.Add(Encoding.ASCII.GetString(sn));
            }
            else c.ShortName = [];
        }
        // Pass 2: everything else gets NAME~N.EXT plus LFN entries.
        foreach (var c in dir.Children)
        {
            if (c.ShortName.Length == 0)
            {
                c.ShortName = GenerateShortName(c.Name, used);
                c.LfnEntries = MakeLfnEntries(c.Name, Checksum(c.ShortName));
                used.Add(Encoding.ASCII.GetString(c.ShortName));
            }
            if (c is DirNode d) AssignNames(d);
        }
    }

    private void Allocate(DirNode dir, ref int next)
    {
        foreach (var c in dir.Children)
        {
            switch (c)
            {
                case FileNode f:
                    int n = (f.Data.Length + ClusterBytes - 1) / ClusterBytes;
                    f.FirstCluster = n == 0 ? 0 : next;
                    next += n;
                    break;
                case DirNode d:
                    int entries = 2 + d.Children.Sum(x => 1 + x.LfnEntries.Count);
                    d.ClusterCount = Math.Max(1, (entries * 32 + ClusterBytes - 1) / ClusterBytes);
                    d.FirstCluster = next;
                    next += d.ClusterCount;
                    Allocate(d, ref next);
                    break;
            }
        }
    }

    private static void BuildChains(DirNode dir, ushort[] fat)
    {
        foreach (var c in dir.Children)
        {
            int count = c switch
            {
                FileNode f => (f.Data.Length + ClusterBytes - 1) / ClusterBytes,
                DirNode d => d.ClusterCount,
                _ => 0,
            };
            for (int i = 0; i < count; i++)
                fat[c.FirstCluster + i] = i == count - 1 ? (ushort)0xFFFF : (ushort)(c.FirstCluster + i + 1);
            if (c is DirNode sub) BuildChains(sub, fat);
        }
    }

    private IEnumerable<byte[]> EntriesFor(DirNode dir)
    {
        foreach (var c in dir.Children)
        {
            foreach (var l in c.LfnEntries) yield return l;
            yield return c switch
            {
                FileNode f => MakeEntry(c.ShortName, 0x20, f.FirstCluster, (uint)f.Data.Length),
                _ => MakeEntry(c.ShortName, 0x10, c.FirstCluster, 0),
            };
        }
    }

    private void WriteContents(DirNode dir, byte[] img, Geometry g)
    {
        foreach (var c in dir.Children)
        {
            long off = ClusterOffset(g, c.FirstCluster);
            switch (c)
            {
                case FileNode f:
                    if (f.Data.Length > 0) f.Data.CopyTo(img, off);
                    break;
                case DirNode d:
                    var entries = new List<byte[]>
                    {
                        MakeEntry(DotName("."), 0x10, d.FirstCluster, 0),
                        MakeEntry(DotName(".."), 0x10, d.Parent == _root ? 0 : d.Parent!.FirstCluster, 0),
                    };
                    entries.AddRange(EntriesFor(d));
                    for (int i = 0; i < entries.Count; i++) entries[i].CopyTo(img, off + i * 32);
                    WriteContents(d, img, g);
                    break;
            }
        }
    }

    private static long ClusterOffset(Geometry g, int cluster) =>
        (g.DataStartSector + (long)(cluster - 2) * SectorsPerCluster) * BytesPerSector;

    private byte[] MakeEntry(byte[] shortName, byte attr, int cluster, uint size)
    {
        var e = new byte[32];
        shortName.CopyTo(e, 0);
        e[11] = attr;
        ushort time = FatTime(_timestamp), date = FatDate(_timestamp);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(14), time);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(16), date);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(18), date);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(22), time);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(24), date);
        BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(26), (ushort)cluster);
        BinaryPrimitives.WriteUInt32LittleEndian(e.AsSpan(28), size);
        return e;
    }

    private static ushort FatTime(DateTime t) => (ushort)((t.Hour << 11) | (t.Minute << 5) | (t.Second / 2));
    private static ushort FatDate(DateTime t) => (ushort)(((Math.Clamp(t.Year, 1980, 2107) - 1980) << 9) | (t.Month << 5) | t.Day);

    // ---------------- names ----------------

    private const string ShortChars = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!#$%&'()-@^_`{}~";

    internal static bool TryShortName(string name, out byte[] sn)
    {
        sn = new byte[11];
        int dot = name.LastIndexOf('.');
        string b = dot < 0 ? name : name[..dot];
        string ext = dot < 0 ? "" : name[(dot + 1)..];
        if (b.Length is 0 or > 8 || ext.Length > 3 || (dot >= 0 && ext.Length == 0)) return false;
        if (!b.All(ShortChars.Contains) || !ext.All(ShortChars.Contains)) return false; // rejects lowercase → LFN keeps case
        Encoding.ASCII.GetBytes(b.PadRight(8) + ext.PadRight(3)).CopyTo(sn, 0);
        return true;
    }

    internal static byte[] GenerateShortName(string name, ISet<string> used)
    {
        int dot = name.LastIndexOf('.');
        string b = Clean(dot <= 0 ? name : name[..dot]);
        string ext = Clean(dot <= 0 ? "" : name[(dot + 1)..]);
        if (ext.Length > 3) ext = ext[..3];
        if (b.Length == 0) b = "FILE";
        for (int n = 1; n < 1_000_000; n++)
        {
            string tail = "~" + n;
            string basePart = b.Length + tail.Length > 8 ? b[..(8 - tail.Length)] : b;
            string full = (basePart + tail).PadRight(8) + ext.PadRight(3);
            if (!used.Contains(full)) return Encoding.ASCII.GetBytes(full);
        }
        throw new InvalidOperationException("Could not generate a unique short name");

        static string Clean(string s) => new(s.ToUpperInvariant().Where(c => c != ' ' && c != '.').Select(c => ShortChars.Contains(c) ? c : '_').ToArray());
    }

    internal static byte Checksum(ReadOnlySpan<byte> shortName)
    {
        byte sum = 0;
        for (int i = 0; i < 11; i++) sum = (byte)(((sum & 1) != 0 ? 0x80 : 0) + (sum >> 1) + shortName[i]);
        return sum;
    }

    internal static List<byte[]> MakeLfnEntries(string name, byte checksum)
    {
        var chars = new List<ushort>(name.Select(c => (ushort)c));
        int count = (chars.Count + 12) / 13;
        if (chars.Count % 13 != 0) { chars.Add(0); while (chars.Count % 13 != 0) chars.Add(0xFFFF); }
        var list = new List<byte[]>();
        for (int seq = count; seq >= 1; seq--) // stored last-part-first
        {
            var e = new byte[32];
            e[0] = (byte)(seq | (seq == count ? 0x40 : 0));
            e[11] = 0x0F;
            e[13] = checksum;
            int baseIdx = (seq - 1) * 13;
            int[] offsets = [1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30];
            for (int i = 0; i < 13; i++)
                BinaryPrimitives.WriteUInt16LittleEndian(e.AsSpan(offsets[i]), chars[baseIdx + i]);
            list.Add(e);
        }
        return list;
    }

    private static byte[] PadLabel(string label) => Encoding.ASCII.GetBytes(label.PadRight(11));
    private static byte[] DotName(string d) => Encoding.ASCII.GetBytes(d.PadRight(11));
}
