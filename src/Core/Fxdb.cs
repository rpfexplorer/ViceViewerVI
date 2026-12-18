using System.Buffers.Binary;
using System.Text;

namespace ViceViewerVI.Core;

// An SGD5 shader library (fxdb), as the engine notes 7.4 describes it (the loader 0x8547ee0 and the effect parser
// 0x851e830): a header, six program lists (VS and mesh, PS, GS, two unused stages, CS), then the effects with their
// per-stage program lists, techniques and passes.
public sealed class Fxdb
{
    public static readonly string[] StageNames = { "Vertex and mesh", "Pixel", "Geometry", "Stage 3", "Stage 4", "Compute" };
    public static readonly string[] StageShort = { "VS", "PS", "GS", "S3", "S4", "CS" };

    public sealed class Program
    {
        public string Name = "";
        public int Stage, Index, Flag;
        public int RecordOffset, RecordLength;    // the whole record in the file
        public int BodyOffset, BodySize;          // the "sgaProg" body: 16 bytes, AGC header, code
        public int HeaderSize, CodeSize, ProgramSize;
        public ulong Hash;                         // the emulator's key: XXH3-64 of the program
        public ulong Tail;                         // the u64 after the body
        public int Extra;                          // bytes of the trailing list(s)
        public HashSet<string> UsedBy = new();
    }

    public sealed record Pass(int[] Programs);   // global program index per stage, -1 = none
    public sealed record Technique(string Name, List<Pass> Passes);
    public sealed class Effect
    {
        public string Name = "";
        public uint MemSize;
        public int[][] Lists = Array.Empty<int[]>();
        public List<Technique> Techniques = new();
    }

    public byte[] Data = Array.Empty<byte>();
    public List<Program>[] Programs = new List<Program>[6];
    public List<Effect> Effects = new();

    public static Fxdb Parse(byte[] d)
    {
        var f = new Fxdb { Data = d };
        int p = 0;
        uint U32() { uint v = BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(p)); p += 4; return v; }
        void Skip(long n) { if (n < 0 || p + n > d.Length) throw new InvalidDataException($"fxdb: runs past the end at 0x{p:x}"); p += (int)n; }
        string Name()
        {
            int len = d[p];
            var s = Encoding.Latin1.GetString(d, p + 1, Math.Max(0, len - 1)).TrimEnd('\0');
            p += 1 + len;
            return s;
        }
        if (U32() != 0x34444753) p += 8;   // "SGD5"
        for (uint i = 0, n = U32(); i < n; i++) Skip(U32());
        Skip(U32());
        for (int stage = 0; stage < 6; stage++)
        {
            var list = f.Programs[stage] = new List<Program>();
            for (uint i = 0, n = U32(); i < n; i++)
            {
                var pr = new Program { Stage = stage, Index = (int)i, RecordOffset = p };
                pr.Name = Name();
                pr.Flag = d[p++];
                pr.BodySize = (int)U32(); pr.BodyOffset = p;
                Skip(pr.BodySize);
                pr.Tail = BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(p)); Skip(8);
                int hdr = p; Skip(0x90);
                int extra = p;
                Skip(U32());
                if (stage == 5 && (BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(hdr + 8)) & 0x0300000000000000) == 0x0200000000000000) Skip(U32());
                pr.Extra = p - extra;
                pr.RecordLength = p - pr.RecordOffset;
                if (pr.BodySize < 16 || Encoding.ASCII.GetString(d, pr.BodyOffset, 7) != "sgaProg") throw new InvalidDataException($"fxdb: {pr.Name} has no sgaProg body");
                pr.HeaderSize = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(pr.BodyOffset + 8));
                pr.CodeSize = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(pr.BodyOffset + 12));
                var code = d.AsSpan(pr.BodyOffset + 16 + pr.HeaderSize, Math.Min(pr.CodeSize, pr.BodySize - 16 - pr.HeaderSize));
                pr.ProgramSize = ProgramSize(code);
                pr.Hash = Xxh3.Hash64(code[..pr.ProgramSize]);
                list.Add(pr);
            }
        }
        for (uint e = 0, ne = U32(); e < ne; e++)
        {
            var ef = new Effect { Name = Name(), MemSize = U32() };
            ef.Lists = new int[6][];
            for (int s = 0; s < 6; s++) { int n = (int)U32(); ef.Lists[s] = new int[n]; for (int k = 0; k < n; k++) ef.Lists[s][k] = (int)U32(); }
            Skip(80);
            foreach (int size in new[] { 16, 24, 68, 36 }) Skip((long)size * U32());
            var techs = new uint[U32()];
            for (int k = 0; k < techs.Length; k++) techs[k] = U32();
            int np = (int)U32(), passAt = p;
            Skip(24L * np);
            Skip(4L * U32());
            uint b = U32(); if (b != 0x80000000) Skip(b);
            Skip(U32()); Skip(U32());
            for (uint k = 0, n = U32() & 0xffffff; k < n; k++) { uint m = U32(); Skip(m == 0x80000000 ? 4 : m); }
            int nn = (int)U32(), namesAt = p; Skip(nn);
            foreach (var t in techs)
            {
                int off = (int)(t & 0x7fff), first = (int)((t >> 15) & 0x1ff), count = (int)(t >> 24);
                if (first + count > np || off >= nn) throw new InvalidDataException($"fxdb: {ef.Name}: bad technique 0x{t:x8}");
                int end = Array.IndexOf(d, (byte)0, namesAt + off, nn - off);
                string tn = Encoding.Latin1.GetString(d, namesAt + off, (end < 0 ? namesAt + nn : end) - namesAt - off);
                var passes = new List<Pass>();
                for (int k = first; k < first + count; k++)
                {
                    var progs = new int[6];
                    for (int s = 0; s < 6; s++)
                    {
                        int local = d[passAt + 24 * k + s];
                        progs[s] = local == 0 || local > ef.Lists[s].Length ? -1 : ef.Lists[s][local - 1];
                        if (progs[s] >= 0 && progs[s] < f.Programs[s].Count) f.Programs[s][progs[s]].UsedBy.Add(ef.Name);
                        else progs[s] = -1;
                    }
                    passes.Add(new Pass(progs));
                }
                ef.Techniques.Add(new Technique(tn, passes));
            }
            f.Effects.Add(ef);
        }
        if (d.Length - p >= 16) throw new InvalidDataException($"fxdb: {d.Length - p} bytes after the last effect");
        return f;
    }

    // shader.cpp ShaderProgramSize(): the 0x30-byte "barefoot" footer gives the code and literal sizes.
    public static int ProgramSize(ReadOnlySpan<byte> code)
    {
        if (code.Length < 0x30) return code.Length;
        var ft = code[^0x30..];
        uint w4 = BinaryPrimitives.ReadUInt32LittleEndian(ft[16..]), w5 = BinaryPrimitives.ReadUInt32LittleEndian(ft[20..]), w6 = BinaryPrimitives.ReadUInt32LittleEndian(ft[24..]);
        long end = ((w5 + 15) & ~15L) + w6;
        if (!ft[..8].SequenceEqual("barefoot"u8) || w4 != 1 || w5 == 0 || end % 4 != 0 || end > code.Length - 0x30) return code.Length;
        return (int)end;
    }
}

// Effect names by the hash a model's shader stores (joaat of the lowercased name), read once per game folder from the
// shader library in shaders.rpf. Empty when the folder has none.
public static class EffectNames
{
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Dictionary<uint, string>>> All = new(StringComparer.OrdinalIgnoreCase);

    // Effects whose colour map's alpha is coverage (decals, cut-out leaves and grass); other effects keep data there
    // (standard_dirt: a dirt mask), so they draw opaque.
    // a vehicle's wiper sweep mask and its stencil against water in the cabin or bed: drawn into masks, never seen
    public static bool Hidden(string effect) => effect.Contains("wipermask") || effect.Contains("stencil");
    public static bool Blends(string effect) => effect.Contains("decal") || effect.Contains("alpha") || effect.Contains("cutout") || effect.Contains("tree") || effect.Contains("grass") || effect.Contains("glass");

    public static Dictionary<uint, string> For(CryptoContext crypto, string dump) =>
        All.GetOrAdd(dump, d => new Lazy<Dictionary<uint, string>>(() => Read(crypto, d))).Value;

    static Dictionary<uint, string> Read(CryptoContext crypto, string dump)
    {
        var names = new Dictionary<uint, string>();
        string rpf = Path.Combine(dump, "shaders.rpf");
        if (!GameFs.FileExists(rpf)) return names;
        var a = new Archive(crypto, GameFs.Open(rpf), "shaders.rpf");
        ulong h = Hashes.Name("shaders/v2/fxdb/sga_ps5_final.fxdb");
        if (a.Entries.FirstOrDefault(e => e.NameHash == h) is not { } entry) return names;
        foreach (var ef in Fxdb.Parse(a.ReadDecoded(entry)).Effects) names.TryAdd(Hashes.Joaat(ef.Name), ef.Name);
        return names;
    }
}
