using Microsoft.Win32.SafeHandles;

namespace ViceViewerVI.Core;

// Read-only byte sources: a file, a window into another source (a stored nested archive), or memory.
public abstract class Source : IDisposable
{
    public virtual void Dispose() { }
    public abstract long Length { get; }
    public abstract int Read(long offset, Span<byte> buf);
    public byte[] ReadBytes(long offset, int n)
    {
        var b = new byte[n];
        int got = 0;
        while (got < n) { int r = Read(offset + got, b.AsSpan(got)); if (r <= 0) break; got += r; }
        if (got != n) throw new EndOfStreamException($"read past end: 0x{offset:x}+0x{n:x} of 0x{Length:x}");
        return b;
    }
}

public sealed class FileSource : Source
{
    readonly SafeFileHandle _h;
    public string Path { get; }
    public override long Length { get; }
    public FileSource(string path)
    {
        Path = path;
        _h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess);
        Length = RandomAccess.GetLength(_h);
    }
    public override int Read(long offset, Span<byte> buf) =>
        offset >= Length ? 0 : RandomAccess.Read(_h, buf.Length > Length - offset ? buf[..(int)(Length - offset)] : buf, offset);
    public override void Dispose() => _h.Dispose();
}

public sealed class WindowSource : Source
{
    readonly Source _p; readonly long _off;
    public override long Length { get; }
    public WindowSource(Source parent, long offset, long length) { _p = parent; _off = offset; Length = length; }
    public override int Read(long offset, Span<byte> buf)
    {
        if (offset >= Length) return 0;
        if (buf.Length > Length - offset) buf = buf[..(int)(Length - offset)];
        return _p.Read(_off + offset, buf);
    }
}

public sealed class MemorySource : Source
{
    readonly byte[] _b;
    public MemorySource(byte[] b) { _b = b; }
    public override long Length => _b.Length;
    public override int Read(long offset, Span<byte> buf)
    {
        if (offset >= _b.Length) return 0;
        int n = (int)Math.Min(buf.Length, _b.Length - offset);
        _b.AsSpan((int)offset, n).CopyTo(buf);
        return n;
    }
}

// Stream over a source range; owns: disposing the stream disposes the source.
public sealed class SourceStream : Stream
{
    readonly Source _s; readonly long _start, _len; readonly bool _owns; long _pos;
    public SourceStream(Source s, long start, long len, bool owns = false) { _s = s; _start = start; _len = len; _owns = owns; }
    protected override void Dispose(bool disposing) { if (disposing && _owns) _s.Dispose(); base.Dispose(disposing); }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
    public override int Read(Span<byte> buffer)
    {
        if (_pos >= _len) return 0;
        if (buffer.Length > _len - _pos) buffer = buffer[..(int)(_len - _pos)];
        int n = _s.Read(_start + _pos, buffer);
        _pos += n; return n;
    }
    public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => false;
    public override long Length => _len;
    public override long Position { get => _pos; set => _pos = Math.Clamp(value, 0, _len); }
    public override void Flush() { }
    public override long Seek(long o, SeekOrigin so) => Position = so switch { SeekOrigin.Begin => o, SeekOrigin.Current => _pos + o, _ => _len + o };
    public override void SetLength(long v) => throw new NotSupportedException();
    public override void Write(byte[] b, int o, int c) => throw new NotSupportedException();
}
