using System.Buffers.Binary;

namespace ViceViewerVI.Core;

// Texture pixel formats by DXGI number (the number the grcTexture header carries) and their decoders: BC1-BC7 and
// the plain formats, to RGBA8. BC6H and BC7 match Pillow's BCn decoder bit for bit.
public static class Bcn
{
    public sealed record Format(int Dxgi, string Name, int BytesPerElement, bool Block, bool Srgb, bool Hdr);

    static readonly Dictionary<int, Format> Formats = new Format[]
    {
        new(2, "R32G32B32A32_FLOAT", 16, false, false, true),
        new(10, "R16G16B16A16_FLOAT", 8, false, false, true),
        new(11, "R16G16B16A16_UNORM", 8, false, false, false),
        new(24, "R10G10B10A2_UNORM", 4, false, false, false),
        new(26, "R11G11B10_FLOAT", 4, false, false, true),
        new(28, "R8G8B8A8_UNORM", 4, false, false, false),
        new(29, "R8G8B8A8_UNORM_SRGB", 4, false, true, false),
        new(34, "R16G16_FLOAT", 4, false, false, true),
        new(35, "R16G16_UNORM", 4, false, false, false),
        new(41, "R32_FLOAT", 4, false, false, true),
        new(49, "R8G8_UNORM", 2, false, false, false),
        new(54, "R16_FLOAT", 2, false, false, true),
        new(56, "R16_UNORM", 2, false, false, false),
        new(61, "R8_UNORM", 1, false, false, false),
        new(65, "A8_UNORM", 1, false, false, false),
        new(71, "BC1_UNORM", 8, true, false, false),
        new(72, "BC1_UNORM_SRGB", 8, true, true, false),
        new(74, "BC2_UNORM", 16, true, false, false),
        new(75, "BC2_UNORM_SRGB", 16, true, true, false),
        new(77, "BC3_UNORM", 16, true, false, false),
        new(78, "BC3_UNORM_SRGB", 16, true, true, false),
        new(80, "BC4_UNORM", 8, true, false, false),
        new(81, "BC4_SNORM", 8, true, false, false),
        new(83, "BC5_UNORM", 16, true, false, false),
        new(84, "BC5_SNORM", 16, true, false, false),
        new(87, "B8G8R8A8_UNORM", 4, false, false, false),
        new(91, "B8G8R8A8_UNORM_SRGB", 4, false, true, false),
        new(95, "BC6H_UF16", 16, true, false, true),
        new(96, "BC6H_SF16", 16, true, false, true),
        new(98, "BC7_UNORM", 16, true, false, false),
        new(99, "BC7_UNORM_SRGB", 16, true, true, false),
    }.ToDictionary(f => f.Dxgi);

    public static Format? Get(int dxgi) => Formats.GetValueOrDefault(dxgi);
    public static string Name(int dxgi) => Formats.TryGetValue(dxgi, out var f) ? f.Name : $"DXGI format {dxgi}";

    // Decodes w x h texels from elements laid out linearly (block rows for BC formats) into RGBA8.
    // HDR formats are clamped to 0..1 (what Pillow does for BC6H) and shown with an sRGB curve when srgbHdr is set.
    public static byte[] Decode(Format f, ReadOnlySpan<byte> src, int w, int h, bool srgbHdr = true)
    {
        var dst = new byte[w * h * 4];
        if (f.Block)
        {
            int bw = (w + 3) / 4, bh = (h + 3) / 4;
            Span<byte> px = stackalloc byte[64];
            for (int by = 0; by < bh; by++)
                for (int bx = 0; bx < bw; bx++)
                {
                    var b = src.Slice((by * bw + bx) * f.BytesPerElement, f.BytesPerElement);
                    DecodeBlock(f.Dxgi, b, px, srgbHdr);
                    for (int y = 0; y < 4 && by * 4 + y < h; y++)
                        for (int x = 0; x < 4 && bx * 4 + x < w; x++)
                            px.Slice((y * 4 + x) * 4, 4).CopyTo(dst.AsSpan(((by * 4 + y) * w + bx * 4 + x) * 4));
                }
            return dst;
        }
        for (int i = 0; i < w * h; i++)
            Plain(f.Dxgi, src.Slice(i * f.BytesPerElement, f.BytesPerElement), dst.AsSpan(i * 4, 4), srgbHdr);
        return dst;
    }

    // One 4x4 block into 64 bytes of RGBA8.
    public static void DecodeBlock(int dxgi, ReadOnlySpan<byte> b, Span<byte> px, bool srgbHdr = true)
    {
        switch (dxgi)
        {
            case 71 or 72: Bc1(b, px, true); break;
            case 74 or 75:
                Bc1(b[8..], px, false);
                for (int i = 0; i < 16; i++) { int a = (b[i / 2] >> (4 * (i & 1))) & 15; px[i * 4 + 3] = (byte)(a * 17); }
                break;
            case 77 or 78:
                Bc1(b[8..], px, false);
                Span<byte> al = stackalloc byte[16]; Bc4(b, al, false);
                for (int i = 0; i < 16; i++) px[i * 4 + 3] = al[i];
                break;
            case 80 or 81:
            {
                Span<byte> r = stackalloc byte[16]; Bc4(b, r, dxgi == 81);
                for (int i = 0; i < 16; i++) { px[i * 4] = px[i * 4 + 1] = px[i * 4 + 2] = r[i]; px[i * 4 + 3] = 255; }
                break;
            }
            case 83 or 84:
            {
                Span<byte> r = stackalloc byte[16], g = stackalloc byte[16];
                Bc4(b, r, dxgi == 84); Bc4(b[8..], g, dxgi == 84);
                for (int i = 0; i < 16; i++) { px[i * 4] = r[i]; px[i * 4 + 1] = g[i]; px[i * 4 + 2] = 0; px[i * 4 + 3] = 255; }
                break;
            }
            case 95 or 96:
            {
                Span<ushort> half = stackalloc ushort[48];
                Bc6h(b, half, dxgi == 96);
                for (int i = 0; i < 16; i++)
                {
                    for (int c = 0; c < 3; c++) px[i * 4 + c] = ToByte((float)BitConverter.UInt16BitsToHalf(half[i * 3 + c]), srgbHdr);
                    px[i * 4 + 3] = 255;
                }
                break;
            }
            case 98 or 99: Bc7(b, px); break;
            default: px.Clear(); break;
        }
    }

    // ---------------------------------------------------------------- plain formats

    static byte ToByte(float v, bool srgb)
    {
        if (!(v > 0)) return 0;
        if (v >= 1) return 255;
        if (!srgb) return (byte)(v * 255);   // truncated, as Pillow does
        v = v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1 / 2.4f) - 0.055f;
        return (byte)(v * 255 + 0.5f);
    }

    static float Half(ReadOnlySpan<byte> s, int o) => (float)BitConverter.UInt16BitsToHalf(BinaryPrimitives.ReadUInt16LittleEndian(s[o..]));

    static void Plain(int dxgi, ReadOnlySpan<byte> s, Span<byte> d, bool srgbHdr)
    {
        d[3] = 255;
        switch (dxgi)
        {
            case 28 or 29: s[..4].CopyTo(d); break;
            case 87 or 91: d[0] = s[2]; d[1] = s[1]; d[2] = s[0]; d[3] = s[3]; break;
            case 24:
            {
                uint v = BinaryPrimitives.ReadUInt32LittleEndian(s);
                d[0] = (byte)((v & 1023) >> 2); d[1] = (byte)(((v >> 10) & 1023) >> 2); d[2] = (byte)(((v >> 20) & 1023) >> 2); d[3] = (byte)((v >> 30) * 85);
                break;
            }
            case 26:
            {
                uint v = BinaryPrimitives.ReadUInt32LittleEndian(s);
                d[0] = ToByte(Small(v & 0x7ff, 6), srgbHdr); d[1] = ToByte(Small((v >> 11) & 0x7ff, 6), srgbHdr); d[2] = ToByte(Small(v >> 22, 5), srgbHdr);
                break;
            }
            case 2: for (int c = 0; c < 4; c++) d[c] = ToByte(BinaryPrimitives.ReadSingleLittleEndian(s[(4 * c)..]), srgbHdr && c < 3); break;
            case 10: for (int c = 0; c < 4; c++) d[c] = ToByte(Half(s, 2 * c), srgbHdr && c < 3); break;
            case 11: for (int c = 0; c < 4; c++) d[c] = s[2 * c + 1]; break;
            case 34: d[0] = ToByte(Half(s, 0), srgbHdr); d[1] = ToByte(Half(s, 2), srgbHdr); d[2] = 0; break;
            case 35: d[0] = s[1]; d[1] = s[3]; d[2] = 0; break;
            case 41: d[0] = d[1] = d[2] = ToByte(BinaryPrimitives.ReadSingleLittleEndian(s), srgbHdr); break;
            case 49: d[0] = s[0]; d[1] = s[1]; d[2] = 0; break;
            case 54: d[0] = d[1] = d[2] = ToByte(Half(s, 0), srgbHdr); break;
            case 56: d[0] = d[1] = d[2] = s[1]; break;
            case 61: d[0] = d[1] = d[2] = s[0]; break;
            case 65: d[0] = d[1] = d[2] = 255; d[3] = s[0]; break;
            default: d.Clear(); break;
        }
    }

    // An unsigned small float with a 5-bit exponent (R11G11B10).
    static float Small(uint v, int mant)
    {
        uint e = v >> mant, m = v & ((1u << mant) - 1);
        if (e == 0) return m / (float)(1 << mant) * MathF.Pow(2, -14);
        if (e == 31) return m == 0 ? float.PositiveInfinity : float.NaN;
        return (1 + m / (float)(1 << mant)) * MathF.Pow(2, (int)e - 15);
    }

    // ---------------------------------------------------------------- BC1-BC5

    static void Bc1(ReadOnlySpan<byte> b, Span<byte> px, bool punchThrough)
    {
        ushort c0 = BinaryPrimitives.ReadUInt16LittleEndian(b), c1 = BinaryPrimitives.ReadUInt16LittleEndian(b[2..]);
        uint idx = BinaryPrimitives.ReadUInt32LittleEndian(b[4..]);
        Span<int> pal = stackalloc int[16];
        static void Rgb(Span<int> pal, ushort c, int k)
        {
            int r = c >> 11, g = (c >> 5) & 63, bl = c & 31;
            pal[k * 4] = (r << 3) | (r >> 2); pal[k * 4 + 1] = (g << 2) | (g >> 4); pal[k * 4 + 2] = (bl << 3) | (bl >> 2); pal[k * 4 + 3] = 255;
        }
        Rgb(pal, c0, 0); Rgb(pal, c1, 1);
        for (int c = 0; c < 3; c++)
        {
            if (c0 > c1 || !punchThrough)
            {
                pal[8 + c] = (2 * pal[c] + pal[4 + c]) / 3;
                pal[12 + c] = (pal[c] + 2 * pal[4 + c]) / 3;
            }
            else { pal[8 + c] = (pal[c] + pal[4 + c]) / 2; pal[12 + c] = 0; }
        }
        pal[11] = 255; pal[15] = c0 > c1 || !punchThrough ? 255 : 0;
        for (int i = 0; i < 16; i++)
        {
            int k = (int)((idx >> (2 * i)) & 3);
            for (int c = 0; c < 4; c++) px[i * 4 + c] = (byte)pal[k * 4 + c];
        }
    }

    static void Bc4(ReadOnlySpan<byte> b, Span<byte> o, bool signed)
    {
        Span<int> v = stackalloc int[8];
        int a0 = signed ? (sbyte)b[0] : b[0], a1 = signed ? (sbyte)b[1] : b[1];
        v[0] = a0; v[1] = a1;
        if (a0 > a1) for (int i = 1; i < 7; i++) v[i + 1] = ((7 - i) * a0 + i * a1) / 7;
        else
        {
            for (int i = 1; i < 5; i++) v[i + 1] = ((5 - i) * a0 + i * a1) / 5;
            v[6] = signed ? -127 : 0; v[7] = signed ? 127 : 255;
        }
        ulong idx = 0;
        for (int i = 0; i < 6; i++) idx |= (ulong)b[2 + i] << (8 * i);
        for (int i = 0; i < 16; i++)
        {
            int x = v[(int)((idx >> (3 * i)) & 7)];
            o[i] = (byte)(signed ? Math.Clamp((x + 127) * 255 / 254, 0, 255) : x);
        }
    }

    // ---------------------------------------------------------------- BC7

    // Partition tables (subset per texel, 64 partitions x 16 texels) and the anchor texels of the second and third
    // subsets; read from Pillow's decoder with crafted blocks.
    static readonly string P2 =
        "00110011001100110001000100010001011101110111011100010011001101110000000100010011001101110111111100010011011111110000000100110111" +
        "00000000000100110011011111111111000000010111111100000000000101110001011111111111000000001111111100001111111111110000000000001111" +
        "00001000111011110111000100000000000000001000111001110011000100000011000100000000000010001100111000000000100011000111001100110001" +
        "00110001000100000000100010001100011001100110011000110110011011000001011111101000000011111111000001110001100011100011100110011100" +
        "01010101010101010000111100001111010110100101101000110011110011000011110000111100010101011010101001101001011010010101101010100101" +
        "01110011110011100001001111001000001100100100110000111011110111000110100110010110001111001100001101100110100110010000011001100000" +
        "01001110010000000010011100100000000000100111001000000100111001000110110010010011001101101100100101100011100111000011100111000110" +
        "01101100110010010110001100111001011111101000000100011000111001110000111100110011001100111111000000100010111011100100010001110111";
    static readonly string P3 =
        "00110011022122220001001122112221000020012211221102220022001101110000000011221122001100110022002200220022111111110011001122112211" +
        "00000000111122220000111111112222000011112222222200120012001200120112011201120112012201220122012200110112112212220011200122002220" +
        "00010011011211220111001120012200000011221122112200220022002211110111011102220222000100012221222100000011012201220000110022102210" +
        "01220122001100000012001211222222011012211221011000000110122112210022110211020022011001102002222200110122012200110000200022112221" +
        "00000002112212220222002200120011001100120022022201200120012001200000111122220000012012012012012001202012120101200011220011220011" +
        "00111122220000110101010122222222000000002121212100221122002211220022001100220011022012210220122101012222222201010000212121212121" +
        "01010101010122220222011102220111000211120002111200002112211221120222011101110222000211121112000201100110011022220000000021122112" +
        "01100110222222220022001100110022002211221122002200000000000021120002000100020001022212220222122201012222222222220111201122012220";
    static readonly byte[] A2 = { 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 2, 8, 2, 2, 8, 8, 15, 2, 8, 2, 2, 8, 8, 2, 2, 15, 15, 6, 8, 2, 8, 15, 15, 2, 8, 2, 2, 2, 15, 15, 6, 6, 2, 6, 8, 15, 15, 2, 2, 15, 15, 15, 15, 15, 2, 2, 15 };
    static readonly byte[] A3a = { 3, 3, 15, 15, 8, 3, 15, 15, 8, 8, 6, 6, 6, 5, 3, 3, 3, 3, 8, 15, 3, 3, 6, 10, 5, 8, 8, 6, 8, 5, 15, 15, 8, 15, 3, 5, 6, 10, 8, 15, 15, 3, 15, 5, 15, 15, 15, 15, 3, 15, 5, 5, 5, 8, 5, 10, 5, 10, 8, 13, 15, 12, 3, 3 };
    static readonly byte[] A3b = { 15, 8, 8, 3, 15, 15, 3, 8, 15, 15, 15, 15, 15, 15, 15, 8, 15, 8, 15, 3, 15, 8, 15, 8, 3, 15, 6, 10, 15, 15, 10, 8, 15, 3, 15, 10, 10, 8, 9, 10, 6, 15, 8, 15, 3, 6, 6, 8, 15, 3, 15, 15, 15, 15, 15, 15, 15, 15, 15, 15, 3, 15, 15, 8 };
    static readonly int[] W2 = { 0, 21, 43, 64 }, W3 = { 0, 9, 18, 27, 37, 46, 55, 64 }, W4 = { 0, 4, 9, 13, 17, 21, 26, 30, 34, 38, 43, 47, 51, 55, 60, 64 };

    // NS, PB, RB, ISB, CB, AB, EPB, SPB, IB, IB2 per mode
    static readonly int[,] Bc7Modes =
    {
        { 3, 4, 0, 0, 4, 0, 1, 0, 3, 0 }, { 2, 6, 0, 0, 6, 0, 0, 1, 3, 0 }, { 3, 6, 0, 0, 5, 0, 0, 0, 2, 0 }, { 2, 6, 0, 0, 7, 0, 1, 0, 2, 0 },
        { 1, 0, 2, 1, 5, 6, 0, 0, 2, 3 }, { 1, 0, 2, 0, 7, 8, 0, 0, 2, 2 }, { 1, 0, 0, 0, 7, 7, 1, 0, 4, 0 }, { 2, 6, 0, 0, 5, 5, 1, 0, 2, 0 },
    };

    ref struct BitReader
    {
        readonly ReadOnlySpan<byte> _b; int _pos;
        public BitReader(ReadOnlySpan<byte> b) { _b = b; _pos = 0; }
        public int Pos { get => _pos; set => _pos = value; }
        public int Read(int n)
        {
            int v = 0;
            for (int i = 0; i < n; i++, _pos++) v |= ((_b[_pos >> 3] >> (_pos & 7)) & 1) << i;
            return v;
        }
    }

    static void Bc7(ReadOnlySpan<byte> b, Span<byte> px)
    {
        int mode = 0;
        while (mode < 8 && (b[0] & (1 << mode)) == 0) mode++;
        if (mode == 8) { px.Clear(); return; }
        int ns = Bc7Modes[mode, 0], pb = Bc7Modes[mode, 1], rb = Bc7Modes[mode, 2], isb = Bc7Modes[mode, 3], cb = Bc7Modes[mode, 4],
            ab = Bc7Modes[mode, 5], epb = Bc7Modes[mode, 6], spb = Bc7Modes[mode, 7], ib = Bc7Modes[mode, 8], ib2 = Bc7Modes[mode, 9];
        var r = new BitReader(b) { Pos = mode + 1 };
        int part = r.Read(pb), rot = r.Read(rb), sel = r.Read(isb);
        Span<int> e = stackalloc int[6 * 4];   // endpoint x channel
        for (int c = 0; c < 3; c++) for (int k = 0; k < ns * 2; k++) e[k * 4 + c] = r.Read(cb);
        for (int k = 0; k < ns * 2; k++) e[k * 4 + 3] = ab > 0 ? r.Read(ab) : 255;
        int cbits = cb, abits = ab;
        if (epb != 0 || spb != 0)
        {
            Span<int> p = stackalloc int[6];
            for (int k = 0; k < (epb != 0 ? ns * 2 : ns); k++) p[k] = r.Read(1);
            for (int k = 0; k < ns * 2; k++)
            {
                int pbit = epb != 0 ? p[k] : p[k >> 1];
                for (int c = 0; c < 3; c++) e[k * 4 + c] = (e[k * 4 + c] << 1) | pbit;
                if (ab > 0) e[k * 4 + 3] = (e[k * 4 + 3] << 1) | pbit;
            }
            cbits++; if (ab > 0) abits++;
        }
        for (int k = 0; k < ns * 2; k++)
        {
            for (int c = 0; c < 3; c++) e[k * 4 + c] = Expand(e[k * 4 + c], cbits);
            if (ab > 0) e[k * 4 + 3] = Expand(e[k * 4 + 3], abits);
        }
        int Subset(int i) => ns == 1 ? 0 : ns == 2 ? P2[part * 16 + i] - '0' : P3[part * 16 + i] - '0';
        bool Anchor(int i) => i == 0 || ns == 2 && i == A2[part] || ns == 3 && (i == A3a[part] || i == A3b[part]);
        Span<int> i1 = stackalloc int[16], i2 = stackalloc int[16];
        for (int i = 0; i < 16; i++) i1[i] = r.Read(Anchor(i) ? ib - 1 : ib);
        if (ib2 > 0) for (int i = 0; i < 16; i++) i2[i] = r.Read(i == 0 ? ib2 - 1 : ib2);
        Span<int> o = stackalloc int[4];
        for (int i = 0; i < 16; i++)
        {
            int s = Subset(i);
            int ci = i1[i], cBits = ib, ai = i1[i], aBits = ib;
            if (ib2 > 0)
            {
                if (sel == 0) { ai = i2[i]; aBits = ib2; }
                else { ci = i2[i]; cBits = ib2; }
            }
            int wc = Weight(cBits, ci), wa = Weight(aBits, ai);
            for (int c = 0; c < 3; c++) o[c] = ((64 - wc) * e[s * 8 + c] + wc * e[s * 8 + 4 + c] + 32) >> 6;
            o[3] = ab > 0 ? ((64 - wa) * e[s * 8 + 3] + wa * e[s * 8 + 7] + 32) >> 6 : 255;
            if (rot > 0) (o[3], o[rot - 1]) = (o[rot - 1], o[3]);
            for (int c = 0; c < 4; c++) px[i * 4 + c] = (byte)o[c];
        }
    }

    static int Weight(int bits, int i) => bits == 2 ? W2[i] : bits == 3 ? W3[i] : W4[i];
    static int Expand(int v, int bits) => (v << (8 - bits)) | (v >> (2 * bits - 8));

    // ---------------------------------------------------------------- BC6H

    // Field layout per mode, in stream order after the mode bits: (field, first bit, count, step). Fields: 0-2 rw gw bw,
    // 3-5 rx gx bx, 6-8 ry gy by, 9-11 rz gz bz, 12 partition. A run with step -1 stores its bits high to low.
    static readonly (int f, int bit, int n, int step)[][] Bc6Layouts = BuildBc6Layouts();
    // mode value -> (layout index, endpoint bits, delta bits r g b, transformed, regions)
    static readonly Dictionary<int, (int layout, int eb, int dr, int dg, int db, bool tr, int regions)> Bc6Modes = new()
    {
        [0] = (0, 10, 5, 5, 5, true, 2), [1] = (1, 7, 6, 6, 6, true, 2), [2] = (2, 11, 5, 4, 4, true, 2), [6] = (3, 11, 4, 5, 4, true, 2),
        [10] = (4, 11, 4, 4, 5, true, 2), [14] = (5, 9, 5, 5, 5, true, 2), [18] = (6, 8, 6, 5, 5, true, 2), [22] = (7, 8, 5, 6, 5, true, 2),
        [26] = (8, 8, 5, 5, 6, true, 2), [30] = (9, 6, 6, 6, 6, false, 2), [3] = (10, 10, 10, 10, 10, false, 1), [7] = (11, 11, 9, 9, 9, true, 1),
        [11] = (12, 12, 8, 8, 8, true, 1), [15] = (13, 16, 4, 4, 4, true, 1),
    };

    static (int, int, int, int)[][] BuildBc6Layouts()
    {
        // the D3D BC6H bit layouts, written as "name[hi:lo]" runs; a run like rw[10:11] is stored in that order
        string[] spec =
        {
            "gy[4] by[4] bz[4] rw[9:0] gw[9:0] bw[9:0] rx[4:0] gz[4] gy[3:0] gx[4:0] bz[0] gz[3:0] bx[4:0] bz[1] by[3:0] ry[4:0] bz[2] rz[4:0] bz[3] d[4:0]",
            "gy[5] gz[4] gz[5] rw[6:0] bz[0] bz[1] by[4] gw[6:0] by[5] bz[2] gy[4] bw[6:0] bz[3] bz[5] bz[4] rx[5:0] gy[3:0] gx[5:0] gz[3:0] bx[5:0] by[3:0] ry[5:0] rz[5:0] d[4:0]",
            "rw[9:0] gw[9:0] bw[9:0] rx[4:0] rw[10] gy[3:0] gx[3:0] gw[10] bz[0] gz[3:0] bx[3:0] bw[10] bz[1] by[3:0] ry[4:0] bz[2] rz[4:0] bz[3] d[4:0]",
            "rw[9:0] gw[9:0] bw[9:0] rx[3:0] rw[10] gz[4] gy[3:0] gx[4:0] gw[10] gz[3:0] bx[3:0] bw[10] bz[1] by[3:0] ry[3:0] bz[0] bz[2] rz[3:0] gy[4] bz[3] d[4:0]",
            "rw[9:0] gw[9:0] bw[9:0] rx[3:0] rw[10] by[4] gy[3:0] gx[3:0] gw[10] bz[0] gz[3:0] bx[4:0] bw[10] by[3:0] ry[3:0] bz[1] bz[2] rz[3:0] bz[4] bz[3] d[4:0]",
            "rw[8:0] by[4] gw[8:0] gy[4] bw[8:0] bz[4] rx[4:0] gz[4] gy[3:0] gx[4:0] bz[0] gz[3:0] bx[4:0] bz[1] by[3:0] ry[4:0] bz[2] rz[4:0] bz[3] d[4:0]",
            "rw[7:0] gz[4] by[4] gw[7:0] bz[2] gy[4] bw[7:0] bz[3] bz[4] rx[5:0] gy[3:0] gx[4:0] bz[0] gz[3:0] bx[4:0] bz[1] by[3:0] ry[5:0] rz[5:0] d[4:0]",
            "rw[7:0] bz[0] by[4] gw[7:0] gy[5] gy[4] bw[7:0] gz[5] bz[4] rx[4:0] gz[4] gy[3:0] gx[5:0] gz[3:0] bx[4:0] bz[1] by[3:0] ry[4:0] bz[2] rz[4:0] bz[3] d[4:0]",
            "rw[7:0] bz[1] by[4] gw[7:0] by[5] gy[4] bw[7:0] bz[5] bz[4] rx[4:0] gz[4] gy[3:0] gx[4:0] bz[0] gz[3:0] bx[5:0] by[3:0] ry[4:0] bz[2] rz[4:0] bz[3] d[4:0]",
            "rw[5:0] gz[4] bz[0] bz[1] by[4] gw[5:0] gy[5] by[5] bz[2] gy[4] bw[5:0] gz[5] bz[3] bz[5] bz[4] rx[5:0] gy[3:0] gx[5:0] gz[3:0] bx[5:0] by[3:0] ry[5:0] rz[5:0] d[4:0]",
            "rw[9:0] gw[9:0] bw[9:0] rx[9:0] gx[9:0] bx[9:0]",
            "rw[9:0] gw[9:0] bw[9:0] rx[8:0] rw[10] gx[8:0] gw[10] bx[8:0] bw[10]",
            "rw[9:0] gw[9:0] bw[9:0] rx[7:0] rw[10:11] gx[7:0] gw[10:11] bx[7:0] bw[10:11]",
            "rw[9:0] gw[9:0] bw[9:0] rx[3:0] rw[10:15] gx[3:0] gw[10:15] bx[3:0] bw[10:15]",
        };
        var fields = new[] { "rw", "gw", "bw", "rx", "gx", "bx", "ry", "gy", "by", "rz", "gz", "bz", "d" };
        return spec.Select(s => s.Split(' ').Select(run =>
        {
            int f = Array.IndexOf(fields, run[..run.IndexOf('[')]);
            var range = run[(run.IndexOf('[') + 1)..^1].Split(':').Select(int.Parse).ToArray();
            int hi = range[0], lo = range.Length > 1 ? range[1] : range[0];
            // [9:0] is stored low to high (bit 0 first); [10:11] and [10:15] are stored high to low
            return hi >= lo ? (f, lo, hi - lo + 1, 1) : (f, lo, lo - hi + 1, -1);
        }).ToArray()).ToArray();
    }

    static void Bc6h(ReadOnlySpan<byte> b, Span<ushort> o, bool signed)
    {
        var r = new BitReader(b);
        int mode = (b[0] & 2) == 0 ? r.Read(2) : r.Read(5);
        if (!Bc6Modes.TryGetValue(mode, out var m)) { o.Clear(); return; }
        Span<int> v = stackalloc int[13];
        foreach (var (f, bit, n, step) in Bc6Layouts[m.layout])
            for (int k = 0; k < n; k++)
            {
                int bitIndex = step > 0 ? bit + k : bit - k;
                v[f] |= r.Read(1) << bitIndex;
            }
        int eb = m.eb, part = v[12];
        int ne = m.regions * 2;
        Span<int> e = stackalloc int[12];   // endpoint (w x y z) x channel
        for (int c = 0; c < 3; c++) { e[c] = v[c]; e[3 + c] = v[3 + c]; e[6 + c] = v[6 + c]; e[9 + c] = v[9 + c]; }
        int[] db = { m.dr, m.dg, m.db };
        int mask = (1 << eb) - 1;
        if (signed) for (int c = 0; c < 3; c++) e[c] = SignExtend(e[c], eb);
        for (int k = 1; k < ne; k++)
            for (int c = 0; c < 3; c++)
            {
                int x = e[k * 3 + c];
                if (m.tr) { x = SignExtend(x, db[c]); x = (e[c] + x) & mask; if (signed) x = SignExtend(x, eb); }
                else if (signed) x = SignExtend(x, db[c]);
                e[k * 3 + c] = x;
            }
        for (int k = 0; k < ne * 3; k++) e[k] = Unquantize(e[k], eb, signed);
        int ib = m.regions == 2 ? 3 : 4;
        r.Pos = m.regions == 2 ? 82 : 65;
        for (int i = 0; i < 16; i++)
        {
            int s = m.regions == 2 ? P2[part * 16 + i] - '0' : 0;
            bool anchor = i == 0 || m.regions == 2 && i == A2[part];
            int idx = r.Read(anchor ? ib - 1 : ib), w = ib == 3 ? W3[idx] : W4[idx];
            for (int c = 0; c < 3; c++)
            {
                int a = e[s * 6 + c], z = e[s * 6 + 3 + c];
                int x = ((64 - w) * a + w * z + 32) >> 6;
                o[i * 3 + c] = Finish(x, signed);
            }
        }
    }

    static int SignExtend(int v, int bits) => (v << (32 - bits)) >> (32 - bits);

    static int Unquantize(int x, int bits, bool signed)
    {
        if (!signed)
        {
            if (bits >= 15) return x;
            if (x == 0) return 0;
            if (x == (1 << bits) - 1) return 0xFFFF;
            return ((x << 16) + 0x8000) >> bits;
        }
        if (bits >= 16) return x;
        bool neg = x < 0; if (neg) x = -x;
        int u = x == 0 ? 0 : x >= (1 << (bits - 1)) - 1 ? 0x7FFF : ((x << 15) + 0x4000) >> (bits - 1);
        return neg ? -u : u;
    }

    static ushort Finish(int x, bool signed)
    {
        if (!signed) return (ushort)((x * 31) >> 6);
        return x < 0 ? (ushort)(0x8000 | ((-x * 31) >> 5)) : (ushort)((x * 31) >> 5);
    }
}
