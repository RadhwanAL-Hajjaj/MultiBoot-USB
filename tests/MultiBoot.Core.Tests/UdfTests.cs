using System.Buffers.Binary;
using System.Text;
using MultiBoot.Core.Iso;

namespace MultiBoot.Core.Tests;

/// <summary>
/// Builds a minimal UDF 1.02 image shaped like Microsoft's ISOs (ISO9660 tree holds only README.TXT, real
/// content is UDF-only): AVDP at sector 256 → VDS (PD, LVD, TD) → FSD → File Entries / FIDs.
/// </summary>
internal static class FakeUdf
{
    private const int S = 2048;
    private const int PartStart = 300; // partition block 0 = sector 300

    public static MemoryStream Build(string label, bool utf16Names, params string[] paths)
    {
        // tree
        var root = new Dir();
        foreach (var p in paths)
        {
            var parts = p.TrimEnd('/').Split('/');
            var cur = root;
            for (int i = 0; i < parts.Length; i++)
            {
                bool dir = i < parts.Length - 1 || p.EndsWith('/');
                if (!cur.Children.TryGetValue(parts[i], out var n)) cur.Children[parts[i]] = n = dir ? new Dir() : new Node();
                cur = n as Dir ?? cur;
            }
        }
        // allocate: block 0 = FSD; each node gets an FE block; each dir also a data block
        int next = 1;
        void Alloc(Node n) { n.Fe = next++; if (n is Dir d) { d.Data = next++; foreach (var c in d.Children.Values) Alloc(c); } }
        Alloc(root);

        var img = new byte[(PartStart + next + 1) * S];
        // ISO9660 PVD + terminator (only so it looks like a real hybrid image)
        var pvd = img.AsSpan(16 * S); pvd[0] = 1; Encoding.ASCII.GetBytes("CD001").CopyTo(pvd[1..]); pvd[6] = 1;
        Encoding.ASCII.GetBytes(label.PadRight(32)).CopyTo(pvd[40..]);
        var term = img.AsSpan(17 * S); term[0] = 255; Encoding.ASCII.GetBytes("CD001").CopyTo(term[1..]);
        Encoding.ASCII.GetBytes("\0BEA01").CopyTo(img, 18 * S);
        Encoding.ASCII.GetBytes("\0NSR02").CopyTo(img, 19 * S);
        Encoding.ASCII.GetBytes("\0TEA01").CopyTo(img, 20 * S);

        // AVDP → VDS at sector 32 (3 sectors)
        Tag(img, 256, 2); U32(img, 256 * S + 16, 3 * S); U32(img, 256 * S + 20, 32);
        Tag(img, 32, 5); U32(img, 32 * S + 188, PartStart);                     // Partition Descriptor
        Tag(img, 33, 6); U32(img, 33 * S + 212, S); U32(img, 33 * S + 252, 0);   // LVD: block size, FSD at lbn 0
        U32(img, 33 * S + 268, 1); img[33 * S + 440] = 1; img[33 * S + 441] = 6; // one Type 1 partition map
        Tag(img, 34, 8);                                                          // Terminating Descriptor
        // FSD: root ICB
        Tag(img, PartStart + 0, 256); U32(img, (PartStart) * S + 400, S); U32(img, PartStart * S + 404, (uint)root.Fe);

        void Emit(Node n)
        {
            int fe = PartStart + n.Fe;
            Tag(img, fe, 261);
            if (n is Dir d)
            {
                var fids = new List<byte[]> { Fid(0x0A, 0, []) }; // parent entry
                foreach (var (name, c) in d.Children)
                    fids.Add(Fid((byte)(c is Dir ? 0x02 : 0x00), c.Fe, Cs0(name, utf16Names)));
                var data = fids.SelectMany(x => x).ToArray();
                data.CopyTo(img, (PartStart + d.Data) * S);
                BinaryPrimitives.WriteInt64LittleEndian(img.AsSpan(fe * S + 56), data.Length);
                U32(img, fe * S + 172, 8);                       // L_AD = one short_ad
                U32(img, fe * S + 176, (uint)data.Length);       // short_ad length
                U32(img, fe * S + 180, (uint)d.Data);            // short_ad position
                foreach (var c in d.Children.Values) Emit(c);
            }
        }
        Emit(root);
        return new MemoryStream(img);
    }

    private static byte[] Fid(byte chars, int icbLbn, byte[] name)
    {
        int len = (38 + name.Length + 3) & ~3;
        var f = new byte[len];
        BinaryPrimitives.WriteUInt16LittleEndian(f, 257);
        f[18] = chars; f[19] = (byte)name.Length;
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(20), S);
        BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(24), (uint)icbLbn);
        name.CopyTo(f, 38);
        return f;
    }

    private static byte[] Cs0(string s, bool utf16) =>
        utf16 ? [16, .. Encoding.BigEndianUnicode.GetBytes(s)] : [8, .. Encoding.Latin1.GetBytes(s)];

    private static void Tag(byte[] img, int sector, ushort id) => BinaryPrimitives.WriteUInt16LittleEndian(img.AsSpan(sector * S), id);
    private static void U32(byte[] img, int off, uint v) => BinaryPrimitives.WriteUInt32LittleEndian(img.AsSpan(off), v);

    private class Node { public int Fe; }
    private sealed class Dir : Node { public readonly Dictionary<string, Node> Children = new(); public int Data; }
}

public class UdfTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Windows_iso_with_udf_only_content_is_classified(bool utf16)
    {
        var iso = FakeUdf.Build("CCCOMA_X64FRE_EN-US_DV9", utf16, "sources/boot.wim", "sources/install.wim", "bootmgr", "efi/boot/bootx64.efi", "efi/microsoft/boot/bcd");
        var info = IsoInspector.Inspect(iso);
        Assert.True(info.HasUdf);
        Assert.Equal(OsFamily.Windows, info.Family);
        Assert.Equal(Distro.WindowsClient, info.Distro);
        Assert.Contains("SOURCES/INSTALL.WIM", info.Markers);
        Assert.Contains("EFI/BOOT/BOOTX64.EFI", info.Markers);
    }

    [Fact]
    public void Udf_lookup_is_case_insensitive_and_type_aware()
    {
        var udf = UdfReader.TryOpen(FakeUdf.Build("X", false, "Sources/Boot.wim", "efi/"))!;
        Assert.NotNull(udf);
        Assert.True(udf.Exists("SOURCES/BOOT.WIM"));
        Assert.False(udf.Exists("SOURCES/BOOT.WIM/"));   // it's a file, not a dir
        Assert.True(udf.Exists("EFI/"));
        Assert.False(udf.Exists("EFI"));                 // it's a dir, not a file
        Assert.False(udf.Exists("NOPE/"));
        Assert.Equal(["Sources", "efi"], udf.ListRoot().Select(e => e.Name).OrderBy(n => n, StringComparer.Ordinal));
    }

    [Fact]
    public void Non_udf_data_returns_null() => Assert.Null(UdfReader.TryOpen(new MemoryStream(new byte[600 * 2048])));

    [Fact]
    public void Real_windows_iso_if_present()
    {
        // Integration check against a real Microsoft ISO when one is available on this machine.
        const string path = @"D:\26100.1742.240906-0331.ge_release_svc_refresh_SERVER_EVAL_x64FRE_en-us.iso";
        if (!File.Exists(path)) return;
        var info = IsoInspector.Inspect(path);
        Assert.Equal(Distro.WindowsServer, info.Distro);
        Assert.Equal(CpuArch.X64, info.Arch);
        Assert.Contains("SOURCES/INSTALL.WIM", info.Markers);
    }
}
