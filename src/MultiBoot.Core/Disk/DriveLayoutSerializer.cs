using System.Buffers.Binary;
using System.Text;

namespace MultiBoot.Core.Disk;

/// <summary>
/// Builds the exact x64 byte layouts of CREATE_DISK and DRIVE_LAYOUT_INFORMATION_EX by hand.
/// Doing it manually (instead of StructLayout + unions) keeps the offsets explicit and unit-testable.
///
///   DRIVE_LAYOUT_INFORMATION_EX (x64)            PARTITION_INFORMATION_EX (x64, 144 bytes)
///   0  DWORD PartitionStyle                      0   DWORD PartitionStyle
///   4  DWORD PartitionCount                      8   LARGE_INTEGER StartingOffset
///   8  union { MBR{Signature,CheckSum}           16  LARGE_INTEGER PartitionLength
///             GPT{DiskId, StartingUsableOffset,  24  DWORD PartitionNumber
///                 UsableLength, MaxPartCount} }  28  BOOLEAN RewritePartition
///   48 PARTITION_INFORMATION_EX[PartitionCount]  29  BOOLEAN IsServicePartition
///                                                32  union { MBR{Type,Boot,Recognized,HiddenSectors@4,PartitionId@8}
///                                                            GPT{Type,Id,Attributes@32,Name[36]@40} }
/// </summary>
public static class DriveLayoutSerializer
{
    public const int HeaderSize = 48;
    public const int EntrySize = 144;
    public const int CreateDiskSize = 24;
    private const int UnionOffset = 32;

    public static byte[] BuildCreateDisk(TargetScheme scheme, uint mbrSignature, Guid gptDiskId)
    {
        var b = new byte[CreateDiskSize];
        if (scheme == TargetScheme.Mbr)
        {
            WriteU32(b, 0, (uint)PartitionStyle.Mbr);
            WriteU32(b, 4, mbrSignature);
        }
        else
        {
            WriteU32(b, 0, (uint)PartitionStyle.Gpt);
            gptDiskId.TryWriteBytes(b.AsSpan(4, 16));
            WriteU32(b, 20, 128); // MaxPartitionCount
        }
        return b;
    }

    public static byte[] BuildDriveLayout(LayoutPlan plan, uint mbrSignature, Guid gptDiskId, Func<Guid>? newGuid = null)
    {
        newGuid ??= Guid.NewGuid;
        // MBR layouts must be submitted as a multiple of 4 entries (the 4 primary slots).
        int count = plan.Scheme == TargetScheme.Mbr ? 4 : plan.Partitions.Count;
        var b = new byte[HeaderSize + count * EntrySize];

        if (plan.Scheme == TargetScheme.Mbr)
        {
            WriteU32(b, 0, (uint)PartitionStyle.Mbr);
            WriteU32(b, 4, (uint)count);
            WriteU32(b, 8, mbrSignature);
        }
        else
        {
            WriteU32(b, 0, (uint)PartitionStyle.Gpt);
            WriteU32(b, 4, (uint)count);
            gptDiskId.TryWriteBytes(b.AsSpan(8, 16));
            // StartingUsableOffset / UsableLength are ignored on SET (driver recomputes them); leave 0.
            WriteU32(b, 40, 128);
        }

        for (int i = 0; i < count; i++)
        {
            int e = HeaderSize + i * EntrySize;
            WriteU32(b, e + 0, (uint)(plan.Scheme == TargetScheme.Mbr ? PartitionStyle.Mbr : PartitionStyle.Gpt));
            b[e + 28] = 1; // RewritePartition = TRUE for every slot (also clears unused MBR slots)

            if (i >= plan.Partitions.Count) continue; // empty MBR slot: zeros

            var p = plan.Partitions[i];
            WriteI64(b, e + 8, p.StartOffset);
            WriteI64(b, e + 16, p.Length);
            WriteU32(b, e + 24, (uint)p.Number);

            int u = e + UnionOffset;
            if (plan.Scheme == TargetScheme.Mbr)
            {
                b[u + 0] = p.MbrType;
                b[u + 1] = (byte)(p.MbrActive ? 1 : 0);
                b[u + 2] = 1; // RecognizedPartition
                WriteU32(b, u + 4, (uint)(p.StartOffset / plan.BytesPerSector)); // HiddenSectors
            }
            else
            {
                p.GptType.TryWriteBytes(b.AsSpan(u, 16));
                newGuid().TryWriteBytes(b.AsSpan(u + 16, 16));
                BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(u + 32), p.GptAttributes);
                var name = Encoding.Unicode.GetBytes(p.GptName.Length > 35 ? p.GptName[..35] : p.GptName);
                name.CopyTo(b.AsSpan(u + 40));
            }
        }
        return b;
    }

    public sealed record ExistingPartition(int Number, long StartOffset, long Length, PartitionStyle Style, byte MbrType, bool MbrActive, Guid GptType);

    /// <summary>Parses the output of IOCTL_DISK_GET_DRIVE_LAYOUT_EX, skipping empty slots.</summary>
    public static (PartitionStyle Style, IReadOnlyList<ExistingPartition> Partitions) ParseDriveLayout(ReadOnlySpan<byte> b)
    {
        var style = (PartitionStyle)BinaryPrimitives.ReadInt32LittleEndian(b);
        int count = BinaryPrimitives.ReadInt32LittleEndian(b[4..]);
        var list = new List<ExistingPartition>();
        for (int i = 0; i < count; i++)
        {
            int e = HeaderSize + i * EntrySize;
            if (e + EntrySize > b.Length) break;
            long start = BinaryPrimitives.ReadInt64LittleEndian(b[(e + 8)..]);
            long len = BinaryPrimitives.ReadInt64LittleEndian(b[(e + 16)..]);
            if (len <= 0) continue;
            int num = BinaryPrimitives.ReadInt32LittleEndian(b[(e + 24)..]);
            var pstyle = (PartitionStyle)BinaryPrimitives.ReadInt32LittleEndian(b[e..]);
            int u = e + UnionOffset;
            list.Add(pstyle == PartitionStyle.Mbr
                ? new ExistingPartition(num, start, len, pstyle, b[u], b[u + 1] != 0, Guid.Empty)
                : new ExistingPartition(num, start, len, pstyle, 0, false, new Guid(b.Slice(u, 16))));
        }
        return (style, list.OrderBy(p => p.StartOffset).ToList());
    }

    private static void WriteU32(byte[] b, int off, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(off), v);
    private static void WriteI64(byte[] b, int off, long v) => BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(off), v);
}
