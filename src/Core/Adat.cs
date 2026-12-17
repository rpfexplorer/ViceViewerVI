using System.Buffers.Binary;

namespace ViceViewerVI.Core;

// An audio bank (magic ADAT): one or more sounds, Opus at 48 kHz. Read from the files (little-endian):
//   header 16 bytes: "ADAT", u16 version (1), u16 flags (high byte 0xff), u32 streams, u32 header size
//   flags bit 6: a u32 (not used here); bit 0: u16 per stream, the index of its first chunk record; bit 5: a u32 and
//   a u32 per stream (not used here); in that order
//   u32 per stream: bits 0-28 its id (a name hash), bits 29-31 how many chunk records it has
//   u64 per chunk record: bits 0-27 offset in the bank, 28-55 size, 56-63 type
//   chunk types read here: 0x55 sound data, 0x76 one sound's format, 0x48 the format of a bank cut in blocks
// A sound's data is 2 KB pages, each holding Opus packets as {u16 size, packet} until a size of 0 or the page's end.
// A bank cut in blocks (flags bit 2) has one 0x48 format: u32 blocks, u32 block size, u32 channels, then 16 bytes a
// channel (u32 id, u32 samples, u16, u16 sample rate, u8 codec, 3 bytes); every block starts with 24 bytes a channel
// (bytes 4-7: its pages in the block) and a u32 a page, padded to 2 KB, then each channel's pages in turn.
public sealed class AdatSound
{
    public uint Id;
    public int SampleRate, Codec = -1;
    public long Samples;         // from the format, all channels together (0: not given)
    internal int Data = -1, DataSize, Channel = -1;   // its own data chunk, or its channel in the bank's blocks
    public string Name => $"0x{Id:x8}";
    public bool IsOpus => Codec == 11;
}

public sealed class AdatBank
{
    public const uint Magic = 0x54414441;   // "ADAT"
    public int Flags, BlockCount, BlockSize, BlockData = -1, BlockDataSize;
    public List<AdatSound> Sounds { get; } = new();

    public static bool IsAdat(ReadOnlySpan<byte> b) => b.Length >= 16 && BinaryPrimitives.ReadUInt32LittleEndian(b) == Magic;

    public static AdatBank Parse(byte[] d)
    {
        if (!IsAdat(d)) throw new InvalidDataException("adat: no ADAT header");
        var bank = new AdatBank { Flags = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(6)) };
        int streams = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(8)), headerSize = BinaryPrimitives.ReadInt32LittleEndian(d.AsSpan(12));
        if (streams == 0) return bank;   // an empty bank: seen, holds no sounds
        if (streams < 0 || streams > 100000 || headerSize > d.Length) throw new InvalidDataException($"adat: {streams} streams, header 0x{headerSize:x} in 0x{d.Length:x} bytes");
        int p = 16 + ((bank.Flags & 0x40) != 0 ? 4 : 0) + ((bank.Flags & 1) != 0 ? 2 * streams : 0) + ((bank.Flags & 0x20) != 0 ? 4 + 4 * streams : 0);
        var info = new uint[streams];
        int chunks = 0;
        for (int i = 0; i < streams; i++) { info[i] = U32(d, p + 4 * i); chunks += (int)(info[i] >> 29); }
        p += 4 * streams;
        if (p + 8 * chunks != headerSize) throw new InvalidDataException($"adat: flags 0x{bank.Flags:x}: the chunk table ends at 0x{p + 8 * chunks:x}, the header at 0x{headerSize:x}");
        for (int i = 0; i < streams; i++)
        {
            var s = new AdatSound { Id = info[i] & 0x1fffffff };
            for (int k = 0; k < (int)(info[i] >> 29); k++, p += 8)
            {
                ulong c = BinaryPrimitives.ReadUInt64LittleEndian(d.AsSpan(p));
                int off = (int)(c & 0xfffffff), size = (int)((c >> 28) & 0xfffffff), type = (int)(c >> 56);
                if ((long)off + size > d.Length && type is 0x55 or 0x76 or 0x48) throw new InvalidDataException($"adat: chunk 0x{type:x2} of stream 0x{s.Id:x} runs past the end");
                switch (type)
                {
                    case 0x55: s.Data = off; s.DataSize = size; break;
                    case 0x76 when size >= 32: s.Samples = U32(d, off); s.SampleRate = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(off + 8)); s.Codec = d[off + 28]; break;
                    case 0x48 when size >= 12: bank.ReadBlockFormat(d, off, size); bank.BlockData = -2; break;
                }
            }
            if (bank.BlockData == -2) { bank.BlockData = s.Data; bank.BlockDataSize = s.DataSize; s.Data = -1; }   // the bank's block data
            else if (s.Data >= 0) bank.Sounds.Add(s);
        }
        return bank;
    }

    void ReadBlockFormat(byte[] d, int off, int size)
    {
        BlockCount = (int)U32(d, off); BlockSize = (int)U32(d, off + 4);
        int channels = (int)U32(d, off + 8);
        if (BlockSize < 4096 || BlockSize % 2048 != 0 || channels <= 0 || 12 + 16 * channels > size) throw new InvalidDataException($"adat: block format: {channels} channels, blocks of 0x{BlockSize:x}");
        for (int c = 0; c < channels; c++)
        {
            int q = off + 12 + 16 * c;
            Sounds.Add(new AdatSound { Id = U32(d, q) & 0x1fffffff, Samples = U32(d, q + 4), SampleRate = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(q + 10)), Codec = d[q + 12], Channel = c });
        }
    }

    // The Opus packets of one sound, in order.
    public List<ReadOnlyMemory<byte>> Packets(byte[] d, AdatSound s)
    {
        var list = new List<ReadOnlyMemory<byte>>();
        if (s.Channel < 0) { Pages(d, s.Data, s.DataSize, list); return list; }
        int channels = Sounds.Count(x => x.Channel >= 0);
        for (int b = 0; b < BlockCount; b++)
        {
            int at = BlockData + b * BlockSize, end = Math.Min(BlockData + BlockDataSize, at + BlockSize);
            if (at + 24 * channels > end) break;
            int total = 0, before = 0;
            for (int c = 0; c < channels; c++) { int n = (int)U32(d, at + 24 * c + 4); if (c < s.Channel) before += n; total += n; }
            int first = at + (24 * channels + 4 * total + 2047) / 2048 * 2048 + before * 2048;
            int pages = (int)U32(d, at + 24 * s.Channel + 4);
            Pages(d, first, Math.Min(pages * 2048, end - first), list);
        }
        return list;
    }

    static void Pages(byte[] d, int at, int size, List<ReadOnlyMemory<byte>> list)
    {
        for (int page = at; page < at + size; page += 2048)
        {
            int end = Math.Min(page + 2048, at + size);
            for (int q = page; q + 2 <= end;)
            {
                int n = BinaryPrimitives.ReadUInt16LittleEndian(d.AsSpan(q));
                if (n == 0 || q + 2 + n > end) break;
                list.Add(d.AsMemory(q + 2, n));
                q += 2 + n;
            }
        }
    }

    // 16-bit PCM, interleaved; channels from the first packet (Opus TOC bit 2: stereo).
    public short[] Decode(byte[] d, AdatSound s, out int channels, out int bad)
    {
        if (!s.IsOpus) throw new NotSupportedException($"codec {s.Codec} is not decoded (only Opus, 11)");
        var packets = Packets(d, s);
        channels = packets.Count > 0 && (packets[0].Span[0] & 4) != 0 ? 2 : 1;
#pragma warning disable CS0618   // the managed decoder, not the factory that may load a native library
        var dec = new Concentus.Structs.OpusDecoder(48000, channels);
#pragma warning restore CS0618
        var pcm = new List<short>(packets.Count * 960 * channels);
        var frame = new short[5760 * channels];
        bad = 0;
        foreach (var pk in packets)
        {
            int n;
            try { n = dec.Decode(pk.Span, frame, 5760, false); }
            catch (Exception) { n = 0; bad++; }   // a bad packet is skipped, not the whole sound
            pcm.AddRange(frame.AsSpan(0, n * channels));
        }
        return pcm.ToArray();
    }

    public static byte[] Wav(short[] pcm, int channels, int rate)
    {
        var b = new byte[44 + pcm.Length * 2];
        var w = b.AsSpan();
        "RIFF"u8.CopyTo(w); BinaryPrimitives.WriteInt32LittleEndian(w[4..], b.Length - 8); "WAVEfmt "u8.CopyTo(w[8..]);
        BinaryPrimitives.WriteInt32LittleEndian(w[16..], 16); BinaryPrimitives.WriteInt16LittleEndian(w[20..], 1);
        BinaryPrimitives.WriteInt16LittleEndian(w[22..], (short)channels); BinaryPrimitives.WriteInt32LittleEndian(w[24..], rate);
        BinaryPrimitives.WriteInt32LittleEndian(w[28..], rate * channels * 2); BinaryPrimitives.WriteInt16LittleEndian(w[32..], (short)(channels * 2));
        BinaryPrimitives.WriteInt16LittleEndian(w[34..], 16); "data"u8.CopyTo(w[36..]); BinaryPrimitives.WriteInt32LittleEndian(w[40..], pcm.Length * 2);
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(pcm.AsSpan()).CopyTo(w[44..]);
        return b;
    }

    static uint U32(byte[] d, int o) => BinaryPrimitives.ReadUInt32LittleEndian(d.AsSpan(o));
}
