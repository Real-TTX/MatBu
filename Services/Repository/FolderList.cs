using System.Buffers;

namespace MatBu.Services.Repository;

/// <summary>The folders whose details are still to be set. In a temporary file: a version may have millions of them.</summary>
internal sealed class FolderList : IDisposable
{
    private readonly FileStream _file = new(Path.Combine(Path.GetTempPath(), $"matbu-folders-{Guid.NewGuid():N}.tmp"),
        new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, BufferSize = 64 * 1024, Options = FileOptions.DeleteOnClose });
    private readonly List<long> _starts = [];

    public void Add(ManifestEntry entry)
    {
        var line = new ArrayBufferWriter<byte>(256);
        ManifestCodec.Write(line, entry);
        _starts.Add(_file.Length);
        _file.Seek(0, SeekOrigin.End);
        _file.Write(line.WrittenSpan);
    }

    public IEnumerable<ManifestEntry> Backwards()
    {
        var end = _file.Length;
        for (var index = _starts.Count - 1; index >= 0; index--)
        {
            var line = new byte[end - _starts[index]];
            _file.Position = _starts[index];
            _file.ReadExactly(line);
            end = _starts[index];
            yield return ManifestCodec.Read(line)[0];
        }
    }

    public void Dispose() => _file.Dispose();
}
