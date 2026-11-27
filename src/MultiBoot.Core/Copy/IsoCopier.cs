using System.Diagnostics;
using System.Security.Cryptography;

namespace MultiBoot.Core.Copy;

public readonly record struct CopyProgress(long BytesCopied, long TotalBytes, double BytesPerSecond)
{
    public double Fraction => TotalBytes == 0 ? 1 : (double)BytesCopied / TotalBytes;
    public TimeSpan? Eta => BytesPerSecond > 0 ? TimeSpan.FromSeconds((TotalBytes - BytesCopied) / BytesPerSecond) : null;
}

public sealed record CopyResult(string Destination, long Bytes, string SourceSha256, string? DestinationSha256)
{
    public bool Verified => DestinationSha256 is not null && DestinationSha256 == SourceSha256;
}

/// <summary>Copies an ISO byte-for-byte, hashing the source on the fly, then optionally re-reads the destination to verify.</summary>
public static class IsoCopier
{
    private const int BufferSize = 4 << 20; // 4 MiB

    public static async Task<CopyResult> CopyAsync(string source, string destination, bool verify = true,
        IProgress<CopyProgress>? progress = null, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(destination))!);
        string temp = destination + ".partial";
        string srcHash;
        long total;

        await using (var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous))
        await using (var dst = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.WriteThrough | FileOptions.Asynchronous))
        {
            total = src.Length;
            dst.SetLength(total); // preallocate: fails fast on FAT32's 4 GiB limit or a full drive
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[BufferSize];
            long copied = 0;
            var sw = Stopwatch.StartNew();
            long lastReport = 0;
            int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                sha.AppendData(buf, 0, n);
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                copied += n;
                if (progress is not null && (sw.ElapsedMilliseconds - lastReport > 200 || copied == total))
                {
                    lastReport = sw.ElapsedMilliseconds;
                    progress.Report(new CopyProgress(copied, total, copied / Math.Max(sw.Elapsed.TotalSeconds, 0.001)));
                }
            }
            await dst.FlushAsync(ct);
            srcHash = Convert.ToHexString(sha.GetHashAndReset());
        }

        if (File.Exists(destination)) File.Delete(destination);
        File.Move(temp, destination);

        // Verify by reading the device, not the Windows file cache (which still holds what we just wrote).
        string? dstHash = verify ? await Task.Run(() => HashFileUnbuffered(destination, ct), ct) : null;
        return new CopyResult(destination, total, srcHash, dstHash);
    }

    public static async Task<string> HashFileAsync(string path, CancellationToken ct = default)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, FileOptions.SequentialScan | FileOptions.Asynchronous);
        using var sha = SHA256.Create();
        return Convert.ToHexString(await sha.ComputeHashAsync(fs, ct));
    }

    private const FileOptions FILE_FLAG_NO_BUFFERING = (FileOptions)0x20000000;

    /// <summary>
    /// SHA-256 of a file read with FILE_FLAG_NO_BUFFERING, so the bytes come from the storage device rather than the
    /// system cache. Unbuffered I/O needs sector-aligned buffers, sizes and offsets, so this reads into aligned
    /// native memory in multiples of 1 MiB (covers 512-byte and 4Kn sectors); the final short read at EOF is allowed.
    /// </summary>
    public static unsafe string HashFileUnbuffered(string path, CancellationToken ct = default)
    {
        const int chunk = 1 << 20;
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FILE_FLAG_NO_BUFFERING | FileOptions.SequentialScan);
        long length = RandomAccess.GetLength(handle);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void* mem = System.Runtime.InteropServices.NativeMemory.AlignedAlloc(chunk, 4096);
        try
        {
            var buf = new Span<byte>(mem, chunk);
            long offset = 0;
            while (offset < length)
            {
                ct.ThrowIfCancellationRequested();
                int n = RandomAccess.Read(handle, buf, offset);
                if (n <= 0) throw new EndOfStreamException($"Unexpected end of {path} at {offset}");
                int use = (int)Math.Min(n, length - offset);
                sha.AppendData(buf[..use]);
                offset += use;
            }
        }
        finally { System.Runtime.InteropServices.NativeMemory.AlignedFree(mem); }
        return Convert.ToHexString(sha.GetHashAndReset());
    }
}
