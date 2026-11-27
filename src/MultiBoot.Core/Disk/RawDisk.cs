using Microsoft.Win32.SafeHandles;

namespace MultiBoot.Core.Disk;

/// <summary>
/// Sector-aligned raw reads/writes on \\.\PhysicalDriveN. Writes are refused unless they fall entirely inside
/// one of the explicitly allowed ranges (the gap before partition 1 and the ESP) — a second line of defence
/// against ever overwriting the data partition by mistake.
/// </summary>
public sealed class RawDisk : IDisposable
{
    private readonly SafeFileHandle _handle;
    private readonly FileStream _stream;
    private readonly List<(long Start, long Length)> _writable = [];
    public int SectorSize { get; }
    public long Size { get; }

    private RawDisk(SafeFileHandle h, int sectorSize, long size, bool write)
    {
        _handle = h;
        _stream = new FileStream(h, write ? FileAccess.ReadWrite : FileAccess.Read, 0);
        SectorSize = sectorSize;
        Size = size;
    }

    public static RawDisk OpenRead(DiskInfo disk) =>
        new(DiskIo.Open(disk.DevicePath, write: false), disk.BytesPerSector, disk.SizeBytes, false);

    public static RawDisk OpenWrite(DiskInfo disk) =>
        new(DiskIo.Open(disk.DevicePath, write: true), disk.BytesPerSector, disk.SizeBytes, true);

    public RawDisk AllowWrite(long start, long length)
    {
        _writable.Add((start, length));
        return this;
    }

    public byte[] Read(long offset, int length)
    {
        CheckAligned(offset, length);
        var buf = new byte[length];
        _stream.Position = offset;
        int total = 0;
        while (total < length)
        {
            int n = _stream.Read(buf, total, length - total);
            if (n == 0) throw new EndOfStreamException($"Short read at {offset + total}");
            total += n;
        }
        return buf;
    }

    public void Write(long offset, ReadOnlySpan<byte> data, IProgress<double>? progress = null)
    {
        CheckAligned(offset, data.Length);
        long end = offset + data.Length;
        if (!_writable.Any(r => offset >= r.Start && end <= r.Start + r.Length))
            throw new InvalidOperationException($"Refusing raw write at {offset:N0} (+{data.Length:N0}): outside the allowed boot regions");
        const int chunk = 1 << 20;
        _stream.Position = offset;
        for (int pos = 0; pos < data.Length; pos += chunk)
        {
            _stream.Write(data.Slice(pos, Math.Min(chunk, data.Length - pos)));
            progress?.Report((double)Math.Min(pos + chunk, data.Length) / data.Length);
        }
        _stream.Flush(flushToDisk: true);
    }

    private void CheckAligned(long offset, int length)
    {
        if (offset % SectorSize != 0 || length % SectorSize != 0)
            throw new ArgumentException($"Raw I/O must be {SectorSize}-byte aligned (offset {offset}, length {length})");
        if (offset < 0 || offset + length > Size)
            throw new ArgumentOutOfRangeException(nameof(offset), "Raw I/O beyond end of disk");
    }

    public void Dispose()
    {
        _stream.Dispose();
        _handle.Dispose();
    }
}
