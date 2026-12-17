using System.Buffers.Binary;
using System.IO.Compression;

namespace ViceViewerVI.Core;

// Component type hashes of the content node (RPF9.md 4.1).
public static class Comp
{
    public const ulong Enc = 0x286030A358A789FB, File = 0x33F70DFAF2C50989, Res = 0xBA180AFB232D1B4B,
        Name = 0x73BCB72DCE74F11F, Joaat = 0xB7076B6245D35FB5, Sig = 0xA096526AC706B66B,
        Dense = 0xB6F5BDB2C66DA2E9, U1 = 0x4EAA16DD829995BC, U2 = 0xF87F70B45142A585;
    public static readonly HashSet<ulong> Known = new() { Enc, File, Res, Name, Joaat, Sig, Dense, U1, U2 };
}

public sealed class EncRecord
{
    public uint KeyId; public ushort Algo; public byte[] Iv = new byte[16];
    public ulong Head, PeriodEnc, PeriodPlain, Tail, Flags;

    // Encrypted byte ranges of an entry's (padded) data of length total: 0x1CC1F90 sets them, 0x2D48270 applies.
    public List<(long a, long b)> Ranges(long total)
    {
        long h = Math.Min((long)Head, total);
        long t = Math.Max(total > (long)Tail ? total - (long)Tail : 0, h);
        var r = new List<(long, long)> { (0, h) };
        long p = h;
        while (p < t && PeriodEnc != 0) { r.Add((p, Math.Min(p + (long)PeriodEnc, t))); p += (long)(PeriodEnc + PeriodPlain); }
        r.Add((t, total));
        r.RemoveAll(x => x.Item2 <= x.Item1);
        return r;
    }
}

public sealed class Entry
{
    public Archive Archive = null!;
    public int Index;
    public ulong? NameHash;          // 64-bit name hash (MurmurHash3, the engine notes 5.2.6)
    public uint? Joaat;
    public long Offset, OnDisk, Size;
    public long VirtSize;            // resources: the virtual block's size (the physical block follows it)
    public int Codec;                // 0 stored, 1 deflate
    public int ResType = -1;         // resource type byte, -1 = plain file
    public bool HasFile => OnDisk > 0 || Size > 0 || ResType >= 0;
    // decoded bytes: a resource is a 16-byte header, the virtual block and the physical block, which the TOC size leaves
    // the header out of (stored resources take Size + 16 bytes on disk; compressed ones keep the header clear)
    public long DecodedSize => ResType > 0 ? Size + 16 : Size;
    public bool IsDirectoryLike;     // no file or resource record
    public EncRecord? Enc;
    public bool Signed;
    public string? Name;             // full path inside the archive, when the hash is known
    public string? NameSource;       // where the name came from
    public string? Magic;            // detected format of the decoded data (lazy, Formats.Probe)
    public string? ProbeError;       // why the first bytes could not be decoded
    public bool IsCompressed => Codec != 0;
    public bool IsEncrypted => Enc != null;
}

public sealed class Archive
{
    public string DisplayName { get; }
    public Source Source { get; }
    public Archive? Parent { get; }
    public Entry? ParentEntry { get; }
    public CryptoContext Crypto { get; }
    public uint EntryCount { get; private set; }
    public uint Version { get; private set; }
    public List<Entry> Entries { get; } = new();
    public string? Problem { get; private set; }     // why the TOC could not be read fully, null when fine
    public int RootRecords { get; private set; }

    public Archive(CryptoContext crypto, Source src, string displayName, Archive? parent = null, Entry? parentEntry = null)
    {
        Crypto = crypto; Source = src; DisplayName = displayName; Parent = parent; ParentEntry = parentEntry;
        try { Parse(); }
        catch (Exception ex) { Problem = ex.Message; }
    }

    public static bool LooksLikeRpf9(ReadOnlySpan<byte> head) =>
        head.Length >= 4 && BinaryPrimitives.ReadUInt32LittleEndian(head) == 0x52504639;

    static uint U32(byte[] b, int o) => BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(o));
    static ushort U16(byte[] b, int o) => BinaryPrimitives.ReadUInt16LittleEndian(b.AsSpan(o));
    static ulong U64(byte[] b, int o) => BinaryPrimitives.ReadUInt64LittleEndian(b.AsSpan(o));

    public byte[]? RootNode, ContentNode;   // decrypted TOC nodes (kept for --verify)

    void Parse()
    {
        byte[] h = Source.ReadBytes(0, 0x40);
        if (!LooksLikeRpf9(h)) throw new InvalidDataException("not an RPF9 archive (no RPF9 magic)");
        uint s0 = U32(h, 4), s1 = U32(h, 8);
        EntryCount = U32(h, 0x24); Version = U32(h, 0x2C);
        if (s1 < 0x20 || 0x40 + (long)s0 > Source.Length) throw new InvalidDataException("TOC size past the end of the file");
        if ((h[0x2E] >> 1) != 3) throw new InvalidDataException($"root descriptor mode {h[0x2E] >> 1} (only mode 3 is known)");
        byte[] toc = Source.ReadBytes(0x40, (int)s1);
        var eb = Crypto.Eboot;
        var rootKey = Crypto.Key(Eboot.RootKeyId) ?? throw new InvalidDataException("root key not in the eboot's key table");
        // CBC: decrypting the whole TOC body under the root descriptor gives the root node correctly at its start.
        uint rootHint = U32(h, 0x1C) + 0x10;          // root node size - 0x10 in every archive checked (0x150)
        int rootLen = (int)Math.Min(toc.Length, Math.Max(0x400, rootHint + 0x20)) & ~15;
        byte[] root = WhiteBox.CbcDecrypt(eb.Decrypt, rootKey, eb.RootIv, toc.AsSpan(0, rootLen));
        RootNode = root;
        if (U32(root, 0) != 1) throw new InvalidDataException("root node does not decrypt (eboot tables or key table wrong?)");
        // {u16 type, u16 n, u32 off} records from +8, 3 or 4 of them (types 5, 6, 9 and maybe 4 or 0x0b); the
        // descriptors start at the end of the list rounded up to 16, where the smallest offset points.
        var recs = new List<(int type, int n, int off)>();
        for (int o = 8; o + 8 <= 0x80; o += 8)
        {
            int t = U16(root, o), n = U16(root, o + 2), off = (int)U32(root, o + 4);
            if (t == 0 || n > 0xFF || off >= root.Length) break;
            recs.Add((t, n, off));
        }
        RootRecords = recs.Count;
        if (recs.Count == 0) throw new InvalidDataException("root node has no records");
        int bas = ((8 + 8 * recs.Count + 15) & ~15) - recs.Min(r => r.off);
        var r5 = recs.FindIndex(r => r.type == 5);
        var r9 = recs.FindIndex(r => r.type == 9);
        if (r5 < 0 || r9 < 0) throw new InvalidDataException("root node has no content descriptor");
        int d = bas + recs[r5].off;
        uint kid = U32(root, d);
        ushort algo = U16(root, d + 4);
        byte[] iv = root.AsSpan(d + 6, 16).ToArray();
        if (algo != 0x10) throw new InvalidDataException($"content node cipher selector 0x{algo:x} (only 0x10 is known)");
        var ck = Crypto.Key(kid) ?? throw new InvalidDataException($"TOC key id 0x{kid:x8} not in the key table");
        // Where the content node starts: the header hint, else after the type-9 record's 0x18 bytes.
        byte[]? node = null; int contentStart = 0;
        foreach (int cand in new[] { (int)rootHint, bas + recs[r9].off + 0x18, 0x160 }.Distinct())
        {
            if (cand <= 0 || cand >= toc.Length || (cand & 15) != 0) continue;
            var head = WhiteBox.CbcDecrypt(eb.Decrypt, ck, iv, toc.AsSpan(cand, Math.Min(0x400, toc.Length - cand) & ~15));
            if (FindTypeTable(head) < 0) continue;
            contentStart = cand;
            node = WhiteBox.CbcDecrypt(eb.Decrypt, ck, iv, toc.AsSpan(cand));
            break;
        }
        if (node == null) throw new InvalidDataException("content node does not decrypt to a component table");
        RootNode = root.AsSpan(0, Math.Min(contentStart, root.Length)).ToArray();
        ContentNode = node;
        ParseContent(node);
    }

    // Type table: normally at +16; a directory block can come first (nested archives), so look for a known hash.
    static int FindTypeTable(byte[] node)
    {
        for (int o = 16; o + 24 <= Math.Min(node.Length, 0x10000); o += 8)
            if (Comp.Known.Contains(U64(node, o))) return o;
        return -1;
    }

    void ParseContent(byte[] node)
    {
        // Type table: normally at +16; a directory block can come first (nested archives), so look for a known hash.
        int o = FindTypeTable(node);
        if (o < 0) throw new InvalidDataException("content node: no component type table found");
        var types = new List<(ulong h, uint cnt, uint off, ushort stride, ushort dense)>();
        bool seenDense = false;
        while (o + 24 <= node.Length)
        {
            var t = (U64(node, o), U32(node, o + 8), U32(node, o + 12), U16(node, o + 16), U16(node, o + 18));
            // more dense types may follow the first one; the index rows come after the last
            if (seenDense && (t.Item5 != 1 || U32(node, o + 20) != 0 || t.Item4 == 0 || t.Item2 > EntryCount)) break;
            types.Add(t); o += 24;
            if (t.Item5 != 0) seenDense = true;
        }
        var sparse = types.Where(t => t.dense == 0).ToList();
        if (sparse.Count == 0) throw new InvalidDataException("content node: no sparse component types");
        uint maxc = sparse.Max(t => t.cnt);
        int w = maxc < 0xFF ? 1 : maxc < 0xFFFF ? 2 : 4;
        long rowsEnd = o + (long)EntryCount * sparse.Count * w;
        int bas = (int)((rowsEnd + 7) & ~7L);
        long need = bas + sparse.Max(t => (long)t.off + (long)t.cnt * t.stride);
        if (need > node.Length) throw new InvalidDataException($"content node: component data past the node end (0x{need:x} > 0x{node.Length:x})");
        for (int e = 0; e < EntryCount; e++)
        {
            var en = new Entry { Archive = this, Index = e };
            for (int s = 0; s < sparse.Count; s++)
            {
                int p = o + (e * sparse.Count + s) * w;
                uint idx = w == 1 ? node[p] : w == 2 ? U16(node, p) : U32(node, p);
                uint none = w == 1 ? 0xFFu : w == 2 ? 0xFFFFu : 0xFFFFFFFFu;
                if (idx == none) continue;
                var t = sparse[s];
                if (idx >= t.cnt) throw new InvalidDataException($"entry {e}: component index {idx} out of range");
                int c = bas + (int)t.off + (int)(idx * t.stride);
                switch (t.h)
                {
                    case Comp.File:
                    {
                        ulong a = U64(node, c), b = U64(node, c + 8), z = U64(node, c + 16);
                        en.Offset = (long)((a & 0xFF_FFFF_FFFF) << 4); en.OnDisk = (long)((b & 0xFF_FFFF_FFFF) << 4);
                        en.Size = (long)(z & 0xFF_FFFF_FFFF); en.Codec = (int)((a >> 48) & 0xFF);
                        break;
                    }
                    case Comp.Res:
                    {
                        uint virt = U32(node, c), phys = U32(node, c + 4), od4 = U32(node, c + 8), off4 = U32(node, c + 12);
                        en.Offset = (long)off4 << 4; en.OnDisk = (long)od4 << 4;
                        en.Size = (virt & 0x7FFFFFF0L) + (phys & 0xFFFFFFF0L);
                        en.VirtSize = virt & 0x7FFFFFF0L;
                        en.ResType = node[c + 16]; en.Codec = node[c + 17];
                        break;
                    }
                    case Comp.Enc:
                    {
                        var r = new EncRecord { KeyId = U32(node, c), Algo = U16(node, c + 4) };
                        node.AsSpan(c + 6, 16).CopyTo(r.Iv);
                        r.Head = U64(node, c + 0x18); r.PeriodEnc = U64(node, c + 0x20); r.PeriodPlain = U64(node, c + 0x28);
                        r.Tail = U64(node, c + 0x30); r.Flags = U64(node, c + 0x38);
                        en.Enc = r; break;
                    }
                    case Comp.Name: en.NameHash = U64(node, c); break;
                    case Comp.Joaat: en.Joaat = U32(node, c); break;
                    case Comp.Sig: en.Signed = true; break;
                }
            }
            en.IsDirectoryLike = en.OnDisk == 0 && en.Size == 0 && en.ResType < 0;
            Entries.Add(en);
        }
    }

    // --- reading entries -------------------------------------------------------------------------------------

    // Resources with codec 1 have a 16-byte clear prefix; the CTR spans and the deflate stream start after it.
    static int Prefix(Entry e) => e.ResType >= 0 && e.Codec == 1 ? 16 : 0;

    public Stream OpenRaw(Entry e)
    {
        long len = e.Codec == 0 && e.Enc == null ? e.Size : e.OnDisk;
        return new SourceStream(Source, e.Offset, len);
    }

    // The decoded content: decrypted spans, then inflated. Throws on unknown codecs or ciphers.
    public Stream OpenDecoded(Entry e) => OpenDecoded(e, true);

    // capped: false leaves the inflated stream uncut, to check that it ends exactly at the TOC size.
    public Stream OpenDecoded(Entry e, bool capped)
    {
        if (e.IsDirectoryLike) return new MemoryStream(Array.Empty<byte>(), false);
        if (e.Codec > 1) throw new NotSupportedException($"codec {e.Codec} (only 0 stored and 1 deflate exist)");
        int pre = Prefix(e);
        long len = e.Codec == 0 && e.Enc == null ? e.DecodedSize : e.OnDisk;
        Stream body = new SourceStream(Source, e.Offset + pre, len - pre);
        if (e.Enc != null)
        {
            if (e.Enc.Algo != 0x11) throw new NotSupportedException($"entry cipher selector 0x{e.Enc.Algo:x} (only 0x11 is known)");
            if ((e.Enc.Flags & 4) == 0) throw new NotSupportedException($"encryption flags 0x{e.Enc.Flags:x}");
            var key = Crypto.Key(e.Enc.KeyId) ?? throw new InvalidDataException($"entry key id 0x{e.Enc.KeyId:x8} not in the key table");
            body = new CtrSpanStream(body, new CtrCipher(Crypto.Eboot.Encrypt, key, e.Enc.Iv), e.Enc.Ranges(len - pre));
        }
        if (e.Codec == 1)
        {
            Stream inf = new DeflateStream(body, CompressionMode.Decompress);
            // the inflated stream alone is exactly the TOC size (checked by --selftest on every archive file); a
            // resource's clear 16-byte prefix is its header and goes in front, as in a stored one
            if (e.DecodedSize != e.Size)
            {
                var head = new byte[pre];
                using (var h = new SourceStream(Source, e.Offset, pre)) h.ReadExactly(head);
                inf = new PrefixStream(head, inf);
            }
            return capped ? new LengthStream(inf, e.DecodedSize) : inf;
        }
        return new LengthStream(body, e.DecodedSize);
    }

    public byte[] ReadDecoded(Entry e, long max = long.MaxValue)
    {
        using var s = OpenDecoded(e);
        long n = Math.Min(e.DecodedSize, max);
        var buf = new byte[n];
        int got = 0;
        while (got < n) { int r = s.Read(buf, got, (int)(n - got)); if (r <= 0) break; got += r; }
        if (got != n) throw new InvalidDataException($"decoded {got} bytes, expected {n}");
        return buf;
    }

    // A nested archive: stored entries are read in place, others are decoded into memory.
    public Archive OpenNested(Entry e, string name)
    {
        Source s = e.Codec == 0 && e.Enc == null
            ? new WindowSource(Source, e.Offset, e.DecodedSize)
            : new MemorySource(ReadDecoded(e));
        return new Archive(Crypto, s, name, this, e);
    }
}

// Decrypts the encrypted spans of a sequential raw stream (positions from its start).
sealed class CtrSpanStream : Stream
{
    readonly Stream _in; readonly CtrCipher _c; readonly List<(long a, long b)> _r; long _pos; int _ri;
    public CtrSpanStream(Stream input, CtrCipher c, List<(long, long)> ranges) { _in = input; _c = c; _r = ranges; }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buf)
    {
        int n = _in.Read(buf);
        long end = _pos + n;
        while (_ri < _r.Count && _r[_ri].b <= _pos) _ri++;
        for (int i = _ri; i < _r.Count && _r[i].a < end; i++)
        {
            long a = Math.Max(_r[i].a, _pos), b = Math.Min(_r[i].b, end);
            if (b > a) _c.Xor(a, buf.Slice((int)(a - _pos), (int)(b - a)));
        }
        _pos = end; return n;
    }
    protected override void Dispose(bool d) { if (d) _in.Dispose(); base.Dispose(d); }
    public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _pos; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long o, SeekOrigin so) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}

// Caps a stream at the TOC size and reports a short stream as an error at its end.
// Some bytes in front of a stream.
sealed class PrefixStream : Stream
{
    readonly byte[] _head; readonly Stream _in; int _at;
    public PrefixStream(byte[] head, Stream s) { _head = head; _in = s; }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buf)
    {
        if (_at >= _head.Length) return _in.Read(buf);
        int n = Math.Min(buf.Length, _head.Length - _at);
        _head.AsSpan(_at, n).CopyTo(buf); _at += n; return n;
    }
    protected override void Dispose(bool d) { if (d) _in.Dispose(); base.Dispose(d); }
    public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long o, SeekOrigin so) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}

public sealed class LengthStream : Stream
{
    readonly Stream _in; readonly long _len; long _pos;
    public LengthStream(Stream s, long len) { _in = s; _len = len; }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buf)
    {
        if (_pos >= _len) return 0;
        if (buf.Length > _len - _pos) buf = buf[..(int)(_len - _pos)];
        int n = _in.Read(buf);
        if (n == 0) throw new InvalidDataException($"data ended at {_pos} bytes, TOC says {_len}");
        _pos += n; return n;
    }
    protected override void Dispose(bool d) { if (d) _in.Dispose(); base.Dispose(d); }
    public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
    public override long Length => _len;
    public override long Position { get => _pos; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long o, SeekOrigin so) => throw new NotSupportedException();
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}
