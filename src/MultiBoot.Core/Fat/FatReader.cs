using System.Buffers.Binary;
using System.Text;

namespace MultiBoot.Core.Fat;

public sealed record FatEntry(string Name, bool IsDirectory, int FirstCluster, uint Size);

/// <summary>Minimal read-only FAT12/16 reader over an in-memory image (ESP-sized). LFN-aware, case-insensitive lookups.</summary>
public sealed class FatReader
{
    private readonly byte[] _img;
    public int BytesPerSector { get; }
    public int SectorsPerCluster { get; }
    public int ReservedSectors { get; }
    public int NumFats { get; }
    public int RootEntryCount { get; }
    public long TotalSectors { get; }
    public int FatSectors { get; }
    public string VolumeLabel { get; }
    public string FsType { get; }
    private readonly long _rootOffset, _dataOffset;
    private readonly bool _fat12;

    public FatReader(byte[] image)
    {
        _img = image;
        var b = image.AsSpan();
        if (b.Length < 512 || b[510] != 0x55 || b[511] != 0xAA) throw new InvalidDataException("No boot sector signature");
        BytesPerSector = BinaryPrimitives.ReadUInt16LittleEndian(b[11..]);
        SectorsPerCluster = b[13];
        ReservedSectors = BinaryPrimitives.ReadUInt16LittleEndian(b[14..]);
        NumFats = b[16];
        RootEntryCount = BinaryPrimitives.ReadUInt16LittleEndian(b[17..]);
        int tot16 = BinaryPrimitives.ReadUInt16LittleEndian(b[19..]);
        TotalSectors = tot16 != 0 ? tot16 : BinaryPrimitives.ReadUInt32LittleEndian(b[32..]);
        FatSectors = BinaryPrimitives.ReadUInt16LittleEndian(b[22..]);
        if (BytesPerSector is not (512 or 1024 or 2048 or 4096) || SectorsPerCluster == 0 || FatSectors == 0 || RootEntryCount == 0)
            throw new InvalidDataException("Not a FAT12/16 volume");
        VolumeLabel = Encoding.ASCII.GetString(b.Slice(43, 11)).TrimEnd();
        FsType = Encoding.ASCII.GetString(b.Slice(54, 8)).TrimEnd();
        _rootOffset = (long)(ReservedSectors + NumFats * FatSectors) * BytesPerSector;
        int rootSectors = (RootEntryCount * 32 + BytesPerSector - 1) / BytesPerSector;
        _dataOffset = _rootOffset + (long)rootSectors * BytesPerSector;
        long clusters = (TotalSectors - _dataOffset / BytesPerSector) / SectorsPerCluster;
        _fat12 = clusters < 4085;
    }

    public ushort FatEntryValue(int cluster, int fatIndex = 0)
    {
        long fatOff = (long)(ReservedSectors + fatIndex * FatSectors) * BytesPerSector;
        if (_fat12)
        {
            long off = fatOff + cluster * 3 / 2;
            ushort v = BinaryPrimitives.ReadUInt16LittleEndian(_img.AsSpan((int)off));
            return (ushort)((cluster & 1) != 0 ? v >> 4 : v & 0xFFF);
        }
        return BinaryPrimitives.ReadUInt16LittleEndian(_img.AsSpan((int)(fatOff + cluster * 2)));
    }

    private bool IsEoc(ushort v) => _fat12 ? v >= 0xFF8 : v >= 0xFFF8;

    public IEnumerable<int> Chain(int first)
    {
        var seen = new HashSet<int>();
        for (int c = first; c >= 2 && seen.Add(c); )
        {
            yield return c;
            ushort next = FatEntryValue(c);
            if (IsEoc(next) || next < 2) yield break;
            c = next;
        }
    }

    private byte[] ReadChain(int first, long? limit = null)
    {
        int clusterBytes = BytesPerSector * SectorsPerCluster;
        using var ms = new MemoryStream();
        foreach (var c in Chain(first))
        {
            long off = _dataOffset + (long)(c - 2) * clusterBytes;
            if (off + clusterBytes > _img.Length) throw new InvalidDataException("Cluster beyond image");
            ms.Write(_img, (int)off, clusterBytes);
            if (limit is { } l && ms.Length >= l) break;
        }
        var data = ms.ToArray();
        return limit is { } lim && data.Length > lim ? data[..(int)lim] : data;
    }

    public IReadOnlyList<FatEntry> ListDirectory(string path = "/")
    {
        var parts = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var entries = ParseDir(_img.AsSpan((int)_rootOffset, RootEntryCount * 32).ToArray());
        foreach (var p in parts)
        {
            var d = entries.FirstOrDefault(e => e.IsDirectory && e.Name.Equals(p, StringComparison.OrdinalIgnoreCase))
                    ?? throw new DirectoryNotFoundException(path);
            entries = ParseDir(ReadChain(d.FirstCluster));
        }
        return entries;
    }

    public byte[]? TryReadFile(string path)
    {
        var norm = path.Replace('\\', '/').Trim('/');
        int slash = norm.LastIndexOf('/');
        IReadOnlyList<FatEntry> dir;
        try { dir = ListDirectory(slash < 0 ? "/" : norm[..slash]); }
        catch (DirectoryNotFoundException) { return null; }
        string name = slash < 0 ? norm : norm[(slash + 1)..];
        var f = dir.FirstOrDefault(e => !e.IsDirectory && e.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (f is null) return null;
        return f.Size == 0 ? [] : ReadChain(f.FirstCluster, f.Size);
    }

    public IEnumerable<string> EnumerateFiles(string path = "/")
    {
        foreach (var e in ListDirectory(path))
        {
            string full = path.TrimEnd('/') + "/" + e.Name;
            if (e.IsDirectory) foreach (var x in EnumerateFiles(full)) yield return x;
            else yield return full;
        }
    }

    private static List<FatEntry> ParseDir(byte[] d)
    {
        var list = new List<FatEntry>();
        var lfn = new SortedDictionary<int, string>();
        for (int off = 0; off + 32 <= d.Length; off += 32)
        {
            byte first = d[off];
            if (first == 0x00) break;
            if (first == 0xE5) { lfn.Clear(); continue; }
            byte attr = d[off + 11];
            if (attr == 0x0F)
            {
                int seq = first & 0x1F;
                var sb = new StringBuilder();
                foreach (int o in new[] { 1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30 })
                {
                    ushort ch = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(off + o));
                    if (ch is 0 or 0xFFFF) break;
                    sb.Append((char)ch);
                }
                lfn[seq] = sb.ToString();
                continue;
            }
            if ((attr & 0x08) != 0) { lfn.Clear(); continue; } // volume label
            string shortBase = Encoding.ASCII.GetString(d, off, 8).TrimEnd();
            string shortExt = Encoding.ASCII.GetString(d, off + 8, 3).TrimEnd();
            if (shortBase is "." or "..") { lfn.Clear(); continue; }
            string name = lfn.Count > 0 ? string.Concat(lfn.Values) : shortExt.Length > 0 ? $"{shortBase}.{shortExt}" : shortBase;
            lfn.Clear();
            list.Add(new FatEntry(name, (attr & 0x10) != 0,
                BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(off + 26)),
                BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(off + 28))));
        }
        return list;
    }
}
