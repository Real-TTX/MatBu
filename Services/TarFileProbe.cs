using System.Buffers.Binary;
using System.Text;

namespace MatBu.Services;

/// <summary>
/// Passes an archive on while it is written and notices whether it contains a file at all. It works on the bytes because a share is archived by
/// smbclient, which is content with a selection that matches nothing. After the first file it only passes on.
/// </summary>
internal sealed class TarFileProbe(Stream inner) : Stream
{
    private const int BlockSize = 512;
    private readonly byte[] _header = new byte[BlockSize];
    private int _headerBytes;
    private long _skip;

    public bool HasFile { get; private set; }

    private void Look(ReadOnlySpan<byte> written)
    {
        while (!HasFile && written.Length > 0)
        {
            if (_skip > 0)
            {
                var skipped = (int)Math.Min(_skip, written.Length);
                _skip -= skipped;
                written = written[skipped..];
                continue;
            }
            var taken = Math.Min(BlockSize - _headerBytes, written.Length);
            written[..taken].CopyTo(_header.AsSpan(_headerBytes));
            _headerBytes += taken;
            written = written[taken..];
            if (_headerBytes < BlockSize) return;
            _headerBytes = 0;
            // Name empty: the blocks of zeros at the end. '0', NUL and '7' are files; the rest are folders, links and extended headers.
            if (_header[0] == 0) continue;
            if (_header[156] is (byte)'0' or 0 or (byte)'7') HasFile = true;
            else _skip = (EntrySize() + BlockSize - 1) / BlockSize * BlockSize;
        }
    }

    /// <summary>Octal digits, or a big-endian number behind a set first bit.</summary>
    private long EntrySize()
    {
        var field = _header.AsSpan(124, 12);
        if ((field[0] & 0x80) != 0) return BinaryPrimitives.ReadInt64BigEndian(field[4..]);
        var digits = Encoding.ASCII.GetString(field).Trim('\0', ' ');
        return digits.Length == 0 ? 0 : Convert.ToInt64(digits, 8);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => inner.Length;
    public override long Position { get => inner.Position; set => throw new NotSupportedException(); }
    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) { Look(buffer); inner.Write(buffer); }
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) { Look(buffer.Span); return inner.WriteAsync(buffer, cancellationToken); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
