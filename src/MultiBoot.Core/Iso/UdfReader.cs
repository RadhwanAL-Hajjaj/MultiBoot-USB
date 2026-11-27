using System.Buffers.Binary;
using System.Text;

namespace MultiBoot.Core.Iso;

/// <summary>
/// Minimal read-only UDF (ECMA-167 / OSTA UDF 1.02–2.01, Type 1 partition maps) directory reader — enough to
/// look up paths on Microsoft ISOs, whose ISO9660 tree contains only a README and whose real content is UDF-only.
/// Metadata-partition (UDF 2.50+) images are not supported: <see cref="TryOpen"/> returns null for them.
/// </summary>
public sealed class UdfReader
{
    private const int Sector = 2048;
    private const ushort TagPartitionDesc = 5, TagLogicalVolumeDesc = 6, TagTerminator = 8;
    private const ushort TagFileSetDesc = 256, TagFileIdentifier = 257, TagFileEntry = 261, TagExtendedFileEntry = 266;

    private readonly Stream _s;
    private readonly long _partitionStart; // sector of partition block 0
    private readonly int _blockSize;
    private readonly (uint Lbn, uint Length) _rootIcb;

    public readonly record struct UdfEntry(string Name, bool IsDirectory, uint IcbLbn);

    private UdfReader(Stream s, long partitionStart, int blockSize, (uint, uint) rootIcb)
    {
        _s = s; _partitionStart = partitionStart; _blockSize = blockSize; _rootIcb = rootIcb;
    }

    public static UdfReader? TryOpen(Stream s)
    {
        try
        {
            var avdp = ReadSector(s, 256);
            if (avdp is null || Tag(avdp) != 2) return null; // Anchor Volume Descriptor Pointer
            uint vdsLen = BinaryPrimitives.ReadUInt32LittleEndian(avdp.AsSpan(16));
            uint vdsLoc = BinaryPrimitives.ReadUInt32LittleEndian(avdp.AsSpan(20));

            long partStart = -1; int blockSize = 0; uint fsdLbn = 0; bool type1Only = true;
            for (uint i = 0; i < Math.Min(vdsLen / Sector, 64u); i++)
            {
                var d = ReadSector(s, vdsLoc + i);
                if (d is null) break;
                ushort t = Tag(d);
                if (t == TagTerminator) break;
                if (t == TagPartitionDesc && partStart < 0)
                    partStart = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(188));
                if (t == TagLogicalVolumeDesc)
                {
                    blockSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(212));
                    fsdLbn = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(252));
                    int nMaps = (int)BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(268));
                    int off = 440;
                    for (int m = 0; m < nMaps && off + 2 <= d.Length; m++)
                    {
                        byte type = d[off], len = d[off + 1];
                        if (type != 1) type1Only = false; // Type 2 = virtual/sparable/metadata partition
                        if (len == 0) break;
                        off += len;
                    }
                }
            }
            if (partStart < 0 || blockSize != Sector || !type1Only) return null;

            var fsd = ReadSector(s, partStart + fsdLbn);
            if (fsd is null || Tag(fsd) != TagFileSetDesc) return null;
            uint rootLen = BinaryPrimitives.ReadUInt32LittleEndian(fsd.AsSpan(400)) & 0x3FFFFFFF;
            uint rootLbn = BinaryPrimitives.ReadUInt32LittleEndian(fsd.AsSpan(404));
            return new UdfReader(s, partStart, blockSize, (rootLbn, rootLen));
        }
        catch (Exception e) when (e is IOException or ArgumentException or IndexOutOfRangeException or ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>Case-insensitive lookup. A trailing '/' means "must be a directory".</summary>
    public bool Exists(string path)
    {
        bool wantDir = path.EndsWith('/');
        var parts = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        uint icb = _rootIcb.Lbn;
        for (int i = 0; i < parts.Length; i++)
        {
            var hit = ListDirectory(icb).FirstOrDefault(e => e.Name.Equals(parts[i], StringComparison.OrdinalIgnoreCase));
            if (hit.Name is null) return false;
            if (i == parts.Length - 1) return hit.IsDirectory == wantDir;
            if (!hit.IsDirectory) return false;
            icb = hit.IcbLbn;
        }
        return wantDir; // root
    }

    public IReadOnlyList<UdfEntry> ListRoot() => ListDirectory(_rootIcb.Lbn);

    internal IReadOnlyList<UdfEntry> ListDirectory(uint icbLbn)
    {
        var data = ReadFileData(icbLbn, maxBytes: 1 << 20);
        var list = new List<UdfEntry>();
        int pos = 0;
        while (pos + 38 <= data.Length)
        {
            if (BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos)) != TagFileIdentifier) break;
            byte chars = data[pos + 18];
            int lfi = data[pos + 19];
            uint lbn = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos + 24));
            int liu = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(pos + 36));
            int nameOff = pos + 38 + liu;
            bool isParent = (chars & 0x08) != 0, isDeleted = (chars & 0x04) != 0;
            if (!isParent && !isDeleted && lfi > 0 && nameOff + lfi <= data.Length)
                list.Add(new UdfEntry(DecodeCs0(data.AsSpan(nameOff, lfi)), (chars & 0x02) != 0, lbn));
            pos += (38 + liu + lfi + 3) & ~3;
        }
        return list;
    }

    private byte[] ReadFileData(uint icbLbn, int maxBytes)
    {
        var fe = ReadSector(_s, _partitionStart + icbLbn) ?? throw new IOException("ICB beyond image");
        ushort tag = Tag(fe);
        int lEa, lAd, adStart;
        if (tag == TagFileEntry) { lEa = I32(fe, 168); lAd = I32(fe, 172); adStart = 176 + lEa; }
        else if (tag == TagExtendedFileEntry) { lEa = I32(fe, 208); lAd = I32(fe, 212); adStart = 216 + lEa; }
        else throw new IOException($"Unexpected ICB tag {tag}");
        long infoLen = BinaryPrimitives.ReadInt64LittleEndian(fe.AsSpan(56));
        int allocType = BinaryPrimitives.ReadUInt16LittleEndian(fe.AsSpan(16 + 18)) & 7;
        int want = (int)Math.Min(infoLen, maxBytes);

        if (allocType == 3) // data embedded in the ICB
            return fe.AsSpan(adStart, Math.Min(lAd, want)).ToArray();

        using var ms = new MemoryStream();
        int adSize = allocType == 0 ? 8 : allocType == 1 ? 16 : throw new IOException($"Unsupported allocation type {allocType}");
        for (int off = adStart; off + adSize <= adStart + lAd && ms.Length < want; off += adSize)
        {
            uint len = BinaryPrimitives.ReadUInt32LittleEndian(fe.AsSpan(off)) & 0x3FFFFFFF;
            uint pos = BinaryPrimitives.ReadUInt32LittleEndian(fe.AsSpan(off + 4));
            if (len == 0) break;
            var buf = new byte[(int)Math.Min(len, want - ms.Length)];
            _s.Position = (_partitionStart + pos) * Sector;
            int read = 0;
            while (read < buf.Length) { int n = _s.Read(buf, read, buf.Length - read); if (n == 0) break; read += n; }
            ms.Write(buf, 0, read);
        }
        return ms.ToArray();
    }

    /// <summary>OSTA Compressed Unicode: compression ID 8 = one byte per char, 16 = UTF-16BE.</summary>
    internal static string DecodeCs0(ReadOnlySpan<byte> d) => d[0] switch
    {
        8 => Encoding.Latin1.GetString(d[1..]),
        16 => Encoding.BigEndianUnicode.GetString(d[1..]),
        _ => "",
    };

    private static ushort Tag(byte[] b) => BinaryPrimitives.ReadUInt16LittleEndian(b);
    private static int I32(byte[] b, int o) => BinaryPrimitives.ReadInt32LittleEndian(b.AsSpan(o));

    private static byte[]? ReadSector(Stream s, long sector)
    {
        long off = sector * Sector;
        if (off + Sector > s.Length) return null;
        var b = new byte[Sector];
        s.Position = off;
        int read = 0;
        while (read < Sector) { int n = s.Read(b, read, Sector - read); if (n == 0) return null; read += n; }
        return b;
    }
}
