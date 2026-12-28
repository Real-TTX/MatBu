using System.Buffers;

namespace MatBu.Services.Repository;

/// <summary>The folders whose details are still to be set. In a temporary file: a version may have millions of them.</summary>
internal sealed class FolderList : IDisposable
{
    private readonly FileStream _file = Create();
    private readonly List<long> _starts = [];

    private static FileStream Create()
    {
        var path = Path.Combine(Path.GetTempPath(), $"matbu-folders-{Guid.NewGuid():N}.tmp");
        var file = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.ReadWrite, BufferSize = 64 * 1024, Options = FileOptions.DeleteOnClose });
        // Windows deletes it also after a crash. Elsewhere it loses its name at once: names of an encrypted repository must not stay behind here.
        if (!OperatingSystem.IsWindows()) File.Delete(path);
        return file;
    }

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
