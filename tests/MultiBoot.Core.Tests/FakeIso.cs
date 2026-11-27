using System.Buffers.Binary;
using System.Text;

namespace MultiBoot.Core.Tests;

/// <summary>Builds a minimal ISO9660 image in memory: PVD at sector 16, terminator at 17, optional UDF VRS, and a directory tree.</summary>
internal sealed class FakeIso
{
    private const int S = 2048;
    private readonly List<string> _paths = [];
    public string VolumeId { get; init; } = "TEST";
    public bool Udf { get; init; }

    public FakeIso With(params string[] paths) { _paths.AddRange(paths); return this; }

    private sealed class Node
    {
        public Dictionary<string, Node> Children { get; } = new(StringComparer.Ordinal);
        public bool IsDir = true;
        public int Lba;
    }

    public MemoryStream Build()
    {
        var root = new Node();
        foreach (var p in _paths)
        {
            bool dir = p.EndsWith('/');
            var parts = p.TrimEnd('/').Split('/');
            var cur = root;
            for (int i = 0; i < parts.Length; i++)
            {
                if (!cur.Children.TryGetValue(parts[i], out var next))
                    cur.Children[parts[i]] = next = new Node { IsDir = i < parts.Length - 1 || dir };
                cur = next;
            }
        }

        int nextLba = 24;
        void Assign(Node n) { if (!n.IsDir) return; n.Lba = nextLba++; foreach (var c in n.Children.Values) Assign(c); }
        Assign(root);

        var img = new byte[(nextLba + 1) * S];
        var pvd = img.AsSpan(16 * S, S);
        pvd[0] = 1; Encoding.ASCII.GetBytes("CD001").CopyTo(pvd[1..]); pvd[6] = 1;
        Pad(pvd.Slice(8, 32), "WIN32");
        Pad(pvd.Slice(40, 32), VolumeId);
        WriteRecord(pvd[156..], root.Lba, S, dir: true, name: [0]);

        var term = img.AsSpan(17 * S, S);
        term[0] = 255; Encoding.ASCII.GetBytes("CD001").CopyTo(term[1..]); term[6] = 1;
        if (Udf)
        {
            Encoding.ASCII.GetBytes("\0BEA01").CopyTo(img.AsSpan(18 * S));
            Encoding.ASCII.GetBytes("\0NSR02").CopyTo(img.AsSpan(19 * S));
            Encoding.ASCII.GetBytes("\0TEA01").CopyTo(img.AsSpan(20 * S));
        }

        void Emit(Node n)
        {
            if (!n.IsDir) return;
            var sec = img.AsSpan(n.Lba * S, S);
            int pos = WriteRecord(sec, n.Lba, S, true, [0]);
            pos += WriteRecord(sec[pos..], n.Lba, S, true, [1]);
            foreach (var (name, child) in n.Children)
            {
                var nb = Encoding.ASCII.GetBytes(child.IsDir ? name : name + ";1");
                pos += WriteRecord(img.AsSpan(n.Lba * S + pos, S - pos), child.IsDir ? child.Lba : 0, child.IsDir ? S : 1234, child.IsDir, nb);
                Emit(child);
            }
        }
        Emit(root);
        return new MemoryStream(img);
    }

    private static int WriteRecord(Span<byte> b, int lba, int size, bool dir, byte[] name)
    {
        int len = 33 + name.Length; if (len % 2 == 1) len++;
        b[0] = (byte)len;
        BinaryPrimitives.WriteUInt32LittleEndian(b[2..], (uint)lba);
        BinaryPrimitives.WriteUInt32BigEndian(b[6..], (uint)lba);
        BinaryPrimitives.WriteUInt32LittleEndian(b[10..], (uint)size);
        BinaryPrimitives.WriteUInt32BigEndian(b[14..], (uint)size);
        b[25] = (byte)(dir ? 2 : 0);
        b[32] = (byte)name.Length;
        name.CopyTo(b[33..]);
        return len;
    }

    private static void Pad(Span<byte> dst, string s)
    {
        dst.Fill((byte)' ');
        Encoding.ASCII.GetBytes(s).CopyTo(dst);
    }
}
