using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ViceViewerVI.Core;

// A ZArchive file (.zar): a whole game folder packed into one file. Read from the file (all numbers big-endian):
//   footer, the last 144 bytes: six sections {u64 offset, u64 size} (compressed data, offset records, names, file tree,
//     two meta sections), a 32-byte hash, u64 the file's size, u32 version 0x61bf3a01, u32 magic 0x169f52d6
//   offset records, 40 bytes each: u64 where a group of 16 blocks starts in the data, then u16 (size - 1) per block
//   data: every file's bytes end to end, cut into 64 KB blocks, each zstd-compressed (stored as is when 64 KB)
//   names: u8 length (bit 7 set: bits 0-6 and the next byte's bits are the length), then the name
//   file tree, 16 bytes a node, node 0 the root: u32 name offset (bit 31 set: a file), then for a file
//     u32 offset low, u32 size low, u32 size bits 32-47 << 16 | offset bits 32-47; for a folder u32 first child, u32 count
public sealed class Zar : IDisposable
{
    const int BlockSize = 65536, CacheBlocks = 256;   // 16 MB of decompressed blocks
    readonly SafeFileHandle _h;
    readonly long _dataOffset;
    readonly byte[] _records, _names, _tree;
    readonly Dictionary<long, LinkedListNode<(long index, byte[] data)>> _cache = new();
    readonly LinkedList<(long index, byte[] data)> _lru = new();
    [ThreadStatic] static ZstdSharp.Decompressor? _zstd;

    public string Path { get; }

    public static bool IsZar(string path) =>
        path.EndsWith(".zar", StringComparison.OrdinalIgnoreCase) && File.Exists(path);

    public Zar(string path)
    {
        Path = path;
        _h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        long len = RandomAccess.GetLength(_h);
        if (len < 144) throw new InvalidDataException("zar: the file is too small");
        var foot = ReadAt(len - 144, 144);
        ulong U(int o) => BinaryPrimitives.ReadUInt64BigEndian(foot.AsSpan(o));
        if (BinaryPrimitives.ReadUInt32BigEndian(foot.AsSpan(140)) != 0x169f52d6 || BinaryPrimitives.ReadUInt32BigEndian(foot.AsSpan(136)) != 0x61bf3a01)
            throw new InvalidDataException("zar: no ZArchive footer (magic or version)");
        if ((long)U(128) != len) throw new InvalidDataException("zar: the footer's size is not the file's size (a cut copy?)");
        byte[] Section(int i, long max)
        {
            ulong off = U(16 * i), size = U(16 * i + 8);
            if (off > (ulong)len || size > (ulong)len - off || size > (ulong)max) throw new InvalidDataException($"zar: section {i} is out of range");
            return ReadAt((long)off, (int)size);
        }
        _dataOffset = (long)U(0);
        _records = Section(1, int.MaxValue);
        _names = Section(2, int.MaxValue);
        _tree = Section(3, int.MaxValue);
        if (_tree.Length < 16 || _tree.Length % 16 != 0 || IsFile(0)) throw new InvalidDataException("zar: the file tree has no root folder");
    }

    byte[] ReadAt(long offset, int n)
    {
        var b = new byte[n];
        for (int got = 0; got < n;)
        {
            int r = RandomAccess.Read(_h, b.AsSpan(got), offset + got);
            if (r <= 0) throw new EndOfStreamException($"zar: read past the end at 0x{offset + got:x}");
            got += r;
        }
        return b;
    }

    uint T(int node, int field) => BinaryPrimitives.ReadUInt32BigEndian(_tree.AsSpan(16 * node + 4 * field));
    public int Nodes => _tree.Length / 16;
    public bool IsFile(int node) => (T(node, 0) & 0x80000000) != 0;
    public long Size(int node) => IsFile(node) ? T(node, 2) | (long)(T(node, 3) & 0xffff0000) << 16 : 0;
    long Start(int node) => T(node, 1) | (long)(T(node, 3) & 0xffff) << 32;

    public string Name(int node)
    {
        int o = (int)(T(node, 0) & 0x7fffffff);
        if (o >= _names.Length) return "";
        int n = _names[o] & 0x7f;
        if ((_names[o] & 0x80) != 0) { n |= _names[o + 1] << 7; o += 2; } else o++;
        return o + n <= _names.Length ? Encoding.UTF8.GetString(_names, o, n) : "";
    }

    public IEnumerable<int> Children(int node)
    {
        if (IsFile(node)) yield break;
        uint first = T(node, 1), count = T(node, 2);
        for (uint i = 0; i < count && first + i < Nodes; i++) yield return (int)(first + i);
    }

    // A path inside the archive ("data/ttdb", "" for the root), case ignored; -1 when it is not there.
    public int Find(string inner)
    {
        int node = 0;
        foreach (var part in inner.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            int next = -1;
            foreach (int c in Children(node))
                if (string.Equals(Name(c), part, StringComparison.OrdinalIgnoreCase)) { next = c; break; }
            if (next < 0) return -1;
            node = next;
        }
        return node;
    }

    public int Read(int node, long offset, Span<byte> buf)
    {
        long size = Size(node);
        if (offset >= size) return 0;
        if (buf.Length > size - offset) buf = buf[..(int)(size - offset)];
        long pos = Start(node) + offset;
        int done = 0;
        while (done < buf.Length)
        {
            var block = Block(pos / BlockSize);
            int at = (int)(pos % BlockSize), n = Math.Min(buf.Length - done, BlockSize - at);
            block.AsSpan(at, n).CopyTo(buf[done..]);
            done += n; pos += n;
        }
        return done;
    }

    byte[] Block(long index)
    {
        lock (_lru)
            if (_cache.TryGetValue(index, out var hit)) { _lru.Remove(hit); _lru.AddFirst(hit); return hit.Value.data; }
        long rec = index / 16; int sub = (int)(index % 16);
        if (40 * rec + 40 > _records.Length) throw new InvalidDataException($"zar: block {index} has no offset record");
        var r = _records.AsSpan((int)(40 * rec));
        long off = (long)BinaryPrimitives.ReadUInt64BigEndian(r);
        for (int i = 0; i < sub; i++) off += BinaryPrimitives.ReadUInt16BigEndian(r[(8 + 2 * i)..]) + 1;
        int csize = BinaryPrimitives.ReadUInt16BigEndian(r[(8 + 2 * sub)..]) + 1;
        var raw = ReadAt(_dataOffset + off, csize);
        byte[] data;
        if (csize == BlockSize) data = raw;
        else
        {
            data = new byte[BlockSize];
            if ((_zstd ??= new ZstdSharp.Decompressor()).Unwrap(raw, data) != BlockSize) throw new InvalidDataException($"zar: block {index} does not decompress to 64 KB");
        }
        lock (_lru)
        {
            if (_cache.ContainsKey(index)) return data;
            _cache[index] = _lru.AddFirst((index, data));
            if (_lru.Count > CacheBlocks) { _cache.Remove(_lru.Last!.Value.index); _lru.RemoveLast(); }
        }
        return data;
    }

    public void Dispose() => _h.Dispose();
}

public sealed class ZarSource : Source
{
    readonly Zar _z; readonly int _node;
    public override long Length { get; }
    public ZarSource(Zar z, int node) { _z = z; _node = node; Length = z.Size(node); }
    public override int Read(long offset, Span<byte> buf) => _z.Read(_node, offset, buf);
}
